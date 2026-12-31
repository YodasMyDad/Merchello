using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// An agent buys under the rules of the checkout page: the same account, terms and payment fee, and it hears before
/// paying what only the buyer can do.
/// </summary>
[Collection("Integration Tests")]
public class UcpCheckoutRulesTests(ServiceTestFixture fixture) : UcpAgentTestBase(fixture)
{
    [Theory]
    [InlineData("account needed", "account_required")]
    [InlineData("terms needed", "terms_required")]
    [InlineData("digital product", "account_required")]
    public async Task StepForTheBuyer_IsReported_AndNothingIsCharged(string rule, string expectedCode)
    {
        if (rule == "account needed")
        {
            CheckoutSettings.GuestCheckoutPolicy = GuestCheckoutPolicy.RequireAccount;
        }
        else if (rule == "terms needed")
        {
            CheckoutSettings.OrderTerms = new OrderTermsSettings { ShowCheckbox = true, CheckboxRequired = true };
        }

        var product = await SeedProductAsync(isDigital: rule == "digital product");

        var session = await CreateAsync(product);

        session["status"]!.GetValue<string>().ShouldBe("requires_escalation");
        Codes(session).ShouldContain(expectedCode);
        ShouldBeAWorkingLink(session["continue_url"]?.GetValue<string>());

        // Reading the session or changing it says the same.
        var id = session["id"]!.GetValue<string>();
        Codes(Json(await Adapter.GetSessionAsync(id, Agent))).ShouldContain(expectedCode);
        Codes(Json(await Adapter.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto { LineItems = [Line(product, 2)] }, Agent)))
            .ShouldContain(expectedCode);

        var completed = await CompleteAsync(id, "plain");

        // The specification: 200 with the checkout, that says what the buyer must do.
        completed.StatusCode.ShouldBe(200);
        Json(completed)["status"]!.GetValue<string>().ShouldBe("requires_escalation");
        Codes(Json(completed)).ShouldContain(expectedCode);
        ShouldBeAWorkingLink(Json(completed)["continue_url"]?.GetValue<string>());
        Charges.ShouldBeEmpty();
        await using var db = Fixture.CreateDbContext();
        (await db.Invoices.AnyAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task WithoutStepsForTheBuyer_TheAgentPays()
    {
        CheckoutSettings.OrderTerms = new OrderTermsSettings { ShowCheckbox = true, CheckboxRequired = false };
        var session = await CreateAsync(await SeedProductAsync());

        session["status"]!.GetValue<string>().ShouldBe("ready_for_complete");
        var completed = await CompleteAsync(session["id"]!.GetValue<string>(), "plain");

        completed.Success.ShouldBeTrue(completed.Error?.Message);
        Charges.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ShopWithOnlyAMethodForTheCheckoutPage_SendsTheBuyerThere()
    {
        SetUpGateway(("cards", PaymentIntegrationType.HostedFields, 0m));
        var session = await CreateAsync(await SeedProductAsync());

        session["ucp"]!["payment_handlers"]!.AsObject().Count.ShouldBe(0);
        session["status"]!.GetValue<string>().ShouldBe("requires_escalation");
        Codes(session).ShouldContain("payment_method_unavailable");
        ShouldBeAWorkingLink(session["continue_url"]?.GetValue<string>());

        // An agent that still knows the method from before.
        var completed = await CompleteAsync(session["id"]!.GetValue<string>(), "cards");

        Json(completed)["status"]!.GetValue<string>().ShouldBe("requires_escalation");
        ShouldBeAWorkingLink(Json(completed)["continue_url"]?.GetValue<string>());
        Charges.ShouldBeEmpty();
    }

    [Fact]
    public async Task StoreWithItsOwnDomain_GetsALinkToThatDomain()
    {
        var website = Settings.Store.WebsiteUrl;
        Settings.Store.WebsiteUrl = "https://second.example.com";
        try
        {
            using (Fixture.GetService<IStoreContext>().BeginScope(Guid.NewGuid(), "second", isDefaultStore: false, isMultiStoreActive: true))
            {
                var session = await CreateAsync(await SeedProductAsync());

                session["continue_url"]!.GetValue<string>().ShouldStartWith("https://second.example.com/ucp/checkout/");
            }
        }
        finally
        {
            Settings.Store.WebsiteUrl = website;
        }
    }

    [Fact]
    public async Task ShopWithItsOwnCheckoutPage_GetsTheSessionIdInTheLink()
    {
        Settings.EnableCheckout = false;

        var session = await CreateAsync(await SeedProductAsync());

        session["continue_url"]!.GetValue<string>().ShouldEndWith($"/checkout/{session["id"]!.GetValue<string>()}");
        session["continue_url"]!.GetValue<string>().ShouldNotContain("/ucp/");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FeeOfThePaymentMethod_IsInTheTotal_BeforeThePayment(bool isChosenOnCreate)
    {
        var product = await SeedProductAsync();
        var payment = Payment("invoice");
        var session = await CreateAsync(product, isChosenOnCreate ? payment : null);
        var id = session["id"]!.GetValue<string>();
        if (!isChosenOnCreate)
        {
            Amount(session, "total").ShouldBe(3_000);
            session = Json(await Adapter.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto { Payment = payment }, Agent));
        }

        Amount(session, "fee").ShouldBe(250);
        Amount(session, "total").ShouldBe(3_250);

        var completed = await CompleteAsync(id, "invoice");

        completed.Success.ShouldBeTrue(completed.Error?.Message);
        Amount(Json(completed), "total").ShouldBe(3_250);
        await ShouldBeInvoicedAndChargedAsync(32.50m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FeeWithTax_IsTheSameInTheSessionThePaymentAndTheInvoice(bool pricesIncludeTax)
    {
        Settings.PricesIncludeTax = pricesIncludeTax;
        Settings.ShippingPricesIncludeTax = pricesIncludeTax;
        var session = await CreateAsync(await SeedProductAsync(taxRate: 20m), Payment("invoice"));

        Amount(session, "total").ShouldBeGreaterThanOrEqualTo(3_250);
        (await CompleteAsync(session["id"]!.GetValue<string>(), "invoice")).Success.ShouldBeTrue();

        await ShouldBeInvoicedAndChargedAsync(Amount(session, "total") / 100m);
    }

    [Fact]
    public async Task FeeThatTheAgentHasNotSeen_IsNotCharged_UntilTheAgentKnowsTheTotal()
    {
        var session = await CreateAsync(await SeedProductAsync());
        var id = session["id"]!.GetValue<string>();

        var first = await CompleteAsync(id, "invoice");

        first.StatusCode.ShouldBe(200);
        Json(first)["status"]!.GetValue<string>().ShouldBe("incomplete");
        Codes(Json(first)).ShouldContain("total_changed");
        Amount(Json(first), "total").ShouldBe(3_250);
        Charges.ShouldBeEmpty();
        Amount(Json(await Adapter.GetSessionAsync(id, Agent)), "total").ShouldBe(3_250);

        var second = await CompleteAsync(id, "invoice");

        second.Success.ShouldBeTrue(second.Error?.Message);
        await ShouldBeInvoicedAndChargedAsync(32.50m);
    }

    [Fact]
    public async Task OtherPaymentMethodAfterADecline_IsChargedWithoutTheFeeOfTheFirst()
    {
        var session = await CreateAsync(await SeedProductAsync(), Payment("invoice"));
        var id = session["id"]!.GetValue<string>();
        GatewayAnswer = _ => Task.FromResult(PaymentResult.Failed("Declined"));
        (await CompleteAsync(id, "invoice")).Success.ShouldBeFalse();
        Charges.ShouldHaveSingleItem().Amount.ShouldBe(32.50m);
        Charges.Clear();
        GatewayAnswer = null;

        var updated = await Adapter.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto { Payment = Payment("plain") }, Agent);
        Amount(Json(updated), "total").ShouldBe(3_000);
        var completed = await CompleteAsync(id, "plain");

        completed.Success.ShouldBeTrue(completed.Error?.Message);
        Charges.ShouldHaveSingleItem().Amount.ShouldBe(30m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LineReplacedByAProductThatIsNotAvailable_DoesNotKeepTheOldProduct(bool namesTheLine)
    {
        var (old, unavailable) = await SeedTwoProductsAsync(isSecondAvailable: false);
        var session = await CreateAsync(old);
        var line = Line(unavailable);
        line.Id = namesTheLine ? session["line_items"]![0]!["id"]!.GetValue<string>() : null;

        var updated = Json(await Adapter.UpdateSessionAsync(
            session["id"]!.GetValue<string>(), new UcpUpdateSessionRequestDto { LineItems = [line] }, Agent));

        updated["line_items"]!.AsArray().ShouldBeEmpty();
        updated["messages"]!.AsArray().ShouldContain(m =>
            m!["code"]!.GetValue<string>() == "item_unavailable" && m["path"]!.GetValue<string>() == "$.line_items[0]");
        updated["status"]!.GetValue<string>().ShouldNotBe("ready_for_complete");
    }

    [Fact]
    public async Task LineReplacedByAnotherProduct_HasOnlyTheNewProduct()
    {
        var (old, replacement) = await SeedTwoProductsAsync(isSecondAvailable: true);
        var session = await CreateAsync(old);
        var line = Line(replacement, 3);
        line.Id = session["line_items"]![0]!["id"]!.GetValue<string>();

        var updated = Json(await Adapter.UpdateSessionAsync(
            session["id"]!.GetValue<string>(), new UcpUpdateSessionRequestDto { LineItems = [line] }, Agent));

        var only = updated["line_items"]!.AsArray().ShouldHaveSingleItem();
        only!["item"]!["id"]!.GetValue<string>().ShouldBe(replacement.Id.ToString());
        only["quantity"]!.GetValue<int>().ShouldBe(3);
    }

    [Fact]
    public async Task ProductThatIsNotAvailable_IsReportedAtItsOwnPlace()
    {
        var (kept, unavailable) = await SeedTwoProductsAsync(isSecondAvailable: false);
        var session = await CreateAsync(kept);
        var keptLine = Line(kept, 2);
        keptLine.Id = session["line_items"]![0]!["id"]!.GetValue<string>();

        var updated = Json(await Adapter.UpdateSessionAsync(
            session["id"]!.GetValue<string>(),
            new UcpUpdateSessionRequestDto { LineItems = [keptLine, Line(unavailable)] },
            Agent));

        updated["line_items"]!.AsArray().ShouldHaveSingleItem()!["quantity"]!.GetValue<int>().ShouldBe(2);
        updated["messages"]!.AsArray().ShouldContain(m =>
            m!["code"]!.GetValue<string>() == "item_unavailable" && m["path"]!.GetValue<string>() == "$.line_items[1]");
    }

    [Fact]
    public async Task DiscountsAfterAChangeOfLines_AreInTheTotalAndOnTheInvoice()
    {
        var product = await SeedProductAsync();
        await SeedAutomaticDiscountAsync(minimumQuantity: 2, percentage: 10m);
        var session = await CreateAsync(product);
        var id = session["id"]!.GetValue<string>();
        Amount(session, "total").ShouldBe(3_000);

        var updated = await SelectDeliveryAsync(Json(await Adapter.UpdateSessionAsync(
            id, new UcpUpdateSessionRequestDto { LineItems = [Line(product, 2)] }, Agent)));

        Amount(updated, "total").ShouldBe(5_000);
        (await CompleteAsync(id, "plain")).Success.ShouldBeTrue();
        await ShouldBeInvoicedAndChargedAsync(50m);
    }
}
