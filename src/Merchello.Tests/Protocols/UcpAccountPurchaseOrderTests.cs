using Merchello.Core.Customers.Models;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// An agent only knows the email address of a buyer. That never opens the account that belongs to it.
/// </summary>
[Collection("Integration Tests")]
public class UcpAccountPurchaseOrderTests(ServiceTestFixture fixture) : UcpAgentTestBase(fixture)
{
    private const string BuyerEmail = "jane@example.com";

    [Theory]
    [InlineData(true, false, null)]
    [InlineData(false, true, null)]
    [InlineData(true, true, 1)] // Also over its credit limit
    [InlineData(true, true, 100_000)]
    public async Task PurchaseOrderForSomebodyElsesAccount_LeadsToTheSignIn(bool isMember, bool hasTerms, int? creditLimit)
    {
        await SeedCustomerAsync(c =>
        {
            c.MemberKey = isMember ? Guid.NewGuid() : null;
            c.HasAccountTerms = hasTerms;
            c.PaymentTermsDays = hasTerms ? 30 : null;
            c.CreditLimit = creditLimit;
        });
        OfferPurchaseOrders();
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();

        var session = Json(await PlacePurchaseOrderAsync(id));

        session["status"]!.GetValue<string>().ShouldBe("requires_escalation");
        Codes(session).ShouldBe(["account_required"]);
        ShouldBeAWorkingLink(session["continue_url"]?.GetValue<string>());
        await using var db = Fixture.CreateDbContext();
        (await db.Invoices.CountAsync()).ShouldBe(0);
    }

    /// <summary>The address can change between two requests, so the answer to the first one does not count.</summary>
    [Fact]
    public async Task AccountThatIsMadeLater_IsProtectedToo()
    {
        OfferPurchaseOrders();
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();
        await SeedCustomerAsync(c => c.HasAccountTerms = true);

        Codes(Json(await PlacePurchaseOrderAsync(id))).ShouldBe(["account_required"]);
    }

    /// <summary>A try that places nothing must not tell an agent which addresses have an account.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("101 characters")]
    public async Task NumberThatCannotBeUsed_IsRefusedTheSame_ForAnyAddress(string number)
    {
        await SeedCustomerAsync(c => c.MemberKey = Guid.NewGuid());
        OfferPurchaseOrders();
        var product = await SeedProductAsync();
        number = number.Length == 0 ? "" : new string('1', 101);

        var known = await TryAsync(BuyerEmail);
        var unknown = await TryAsync("nobody@example.com");

        known.Success.ShouldBeFalse();
        (known.StatusCode, known.Error?.Code, known.Error?.Message).ShouldBe((unknown.StatusCode, unknown.Error?.Code, unknown.Error?.Message));
        await using var db = Fixture.CreateDbContext();
        (await db.Invoices.CountAsync()).ShouldBe(0);

        async Task<ProtocolResponse> TryAsync(string email)
        {
            var id = (await CreateAsync(product, change: r => r.Buyer!.Email = email))["id"]!.GetValue<string>();
            return await PlacePurchaseOrderAsync(id, number);
        }
    }

    [Fact]
    public async Task AnswerForAnAccount_DoesNotSayThatTheAddressIsKnown()
    {
        await SeedCustomerAsync(c => c.MemberKey = Guid.NewGuid());
        OfferPurchaseOrders();
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();

        var text = Json(await PlacePurchaseOrderAsync(id))["messages"]![0]!["content"]!.GetValue<string>();

        text.ShouldNotContain("address");
        text.ShouldNotContain("account");
    }

    /// <summary>The first try leaves an unpaid invoice of the account. The agent then changes the address.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnpaidInvoiceOfAnAccount_IsNotReusedForAPurchaseOrder(bool changesOnComplete)
    {
        await SeedCustomerAsync(c =>
        {
            c.MemberKey = Guid.NewGuid();
            c.HasAccountTerms = true;
        });
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();
        GatewayAnswer = _ => Task.FromResult(PaymentResult.Failed("Card declined"));
        (await CompleteAsync(id, "plain")).Success.ShouldBeFalse();
        OfferPurchaseOrders();
        var other = new UcpBuyerInfoDto { FirstName = "Eve", LastName = "Doe", Email = "eve@example.com", PhoneNumber = "+12125550100" };
        if (!changesOnComplete)
        {
            Json(await Adapter.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto { Buyer = other }, Agent));
        }

        await PlacePurchaseOrderAsync(id, buyer: changesOnComplete ? other : null);

        await using var db = Fixture.CreateDbContext();
        var account = await db.Customers.Where(c => c.Email == BuyerEmail).Select(c => c.Id).SingleAsync();
        (await db.Invoices.AsNoTracking().Where(i => !i.IsCancelled && i.PurchaseOrder != null).ToListAsync())
            .ShouldHaveSingleItem().CustomerId.ShouldNotBe(account);
    }

    /// <summary>Paying at once is allowed for any address, but without what the account gives its owner.</summary>
    [Fact]
    public async Task PaymentWithTheAddressOfAnAccount_GetsNothingOfThatAccount()
    {
        await SeedCustomerAsync(c =>
        {
            c.MemberKey = Guid.NewGuid();
            c.HasAccountTerms = true;
            c.PaymentTermsDays = 30;
            c.TaxExempt = true;
        });
        var session = await CreateAsync(await SeedProductAsync(taxRate: 20m));

        Json(await CompleteAsync(session["id"]!.GetValue<string>(), "plain"))["status"]!.GetValue<string>().ShouldBe("completed");

        await using var db = Fixture.CreateDbContext();
        var invoice = await db.Invoices.AsNoTracking().SingleAsync();
        invoice.Tax.ShouldBeGreaterThan(0m);
        invoice.DueDate.ShouldBeNull();
        Charges.ShouldHaveSingleItem().SavedPaymentMethodId.ShouldBeNull();
        (Amount(session, "total") / 100m).ShouldBe(invoice.Total);
    }

    private async Task SeedCustomerAsync(Action<Customer> change)
    {
        var builder = Fixture.CreateDataBuilder();
        change(builder.CreateCustomer(BuyerEmail));
        await builder.SaveChangesAsync();
        Fixture.DbContext.ChangeTracker.Clear();
    }
}
