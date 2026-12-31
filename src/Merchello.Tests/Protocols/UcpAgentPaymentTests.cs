using Merchello.Core;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.BuiltIn;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Core.Webhooks.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// What a payment of an agent asks the gateway for, and when the shop hears of the order.
/// </summary>
[Collection("Integration Tests")]
public class UcpAgentPaymentTests(ServiceTestFixture fixture) : UcpAgentTestBase(fixture)
{
    [Theory]
    [InlineData("GBP", 0.8)]
    [InlineData("JPY", 157.33)]
    [InlineData("KWD", 0.307)]
    public async Task ForeignCheckout_IsChargedInItsOwnCurrency(string currency, double rate)
    {
        Fixture.SetExchangeRate("USD", currency, (decimal)rate);
        Fixture.SetExchangeRate(currency, "USD", 1m / (decimal)rate);
        Currency = currency;
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();

        Json(await CompleteAsync(id, "plain"))["status"]!.GetValue<string>().ShouldBe("completed");

        await using var db = Fixture.CreateDbContext();
        var invoice = await db.Invoices.AsNoTracking().SingleAsync();
        var charge = Charges.ShouldHaveSingleItem();
        invoice.CurrencyCode.ShouldBe(currency);
        (charge.Amount, charge.CurrencyCode).ShouldBe((invoice.Total, currency));
    }

    /// <summary>The order is announced to other systems once it is paid, and once only.</summary>
    [Fact]
    public async Task DeclinedPayment_AnnouncesNoOrder_AndThePaymentAfterItAnnouncesItOnce()
    {
        await SubscribeAsync(Constants.WebhookTopics.OrderCreated);
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();
        GatewayAnswer = _ => Task.FromResult(PaymentResult.Failed("Card declined"));

        (await CompleteAsync(id, "plain")).Success.ShouldBeFalse();
        (await AnnouncedAsync(Constants.WebhookTopics.OrderCreated)).ShouldBe(0);

        GatewayAnswer = null;
        Json(await CompleteAsync(id, "plain"))["status"]!.GetValue<string>().ShouldBe("completed");
        (await AnnouncedAsync(Constants.WebhookTopics.OrderCreated)).ShouldBe(1);
    }

    [Fact]
    public async Task PaymentWithoutAnAnswer_AnnouncesTheOrderOnceItArrives()
    {
        await SubscribeAsync(Constants.WebhookTopics.OrderCreated);
        GatewayAnswer = _ => Task.FromResult(PaymentResult.TransientFailure("No answer"));
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();

        await CompleteAsync(id, "plain");
        (await AnnouncedAsync(Constants.WebhookTopics.OrderCreated)).ShouldBe(0);

        var invoice = await RecordTheMoneyAsync();
        await Fixture.GetService<IInvoiceService>().PublishDeferredInvoiceNotificationsAsync(invoice);
        await Fixture.GetService<IInvoiceService>().PublishDeferredInvoiceNotificationsAsync(invoice);

        (await AnnouncedAsync(Constants.WebhookTopics.OrderCreated)).ShouldBe(1);
        Json(await Adapter.GetSessionAsync(id, Agent))["status"]!.GetValue<string>().ShouldBe("completed");
    }

    [Fact]
    public async Task PurchaseOrder_IsAnnouncedOnce_AlthoughNothingIsPaidYet()
    {
        await SubscribeAsync(Constants.WebhookTopics.OrderCreated);
        OfferPurchaseOrders();
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();

        Json(await PlacePurchaseOrderAsync(id))["status"]!.GetValue<string>().ShouldBe("completed");

        (await AnnouncedAsync(Constants.WebhookTopics.OrderCreated)).ShouldBe(1);
        await using var db = Fixture.CreateDbContext();
        (await db.Invoices.AsNoTracking().SingleAsync()).PurchaseOrder.ShouldBe("PO-1");
    }

    /// <summary>Staff see that the money arrived and record it by hand. Nobody else tells the session.</summary>
    [Fact]
    public async Task PaymentThatStaffRecord_EndsTheSession()
    {
        await SubscribeAsync(Constants.WebhookTopics.OrderCreated);
        GatewayAnswer = _ => Task.FromResult(PaymentResult.TransientFailure("No answer"));
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();
        await CompleteAsync(id, "plain");

        await RecordTheMoneyAsync();

        Json(await Adapter.GetSessionAsync(id, Agent))["status"]!.GetValue<string>().ShouldBe("completed");
        Json(await Adapter.GetSessionAsync(id, Agent))["status"]!.GetValue<string>().ShouldBe("completed");
        (await AnnouncedAsync(Constants.WebhookTopics.OrderCreated)).ShouldBe(1);
    }

    [Fact]
    public async Task PaymentWithoutAnAnswer_IsReadAsBeingProcessed()
    {
        GatewayAnswer = _ => Task.FromResult(PaymentResult.TransientFailure("No answer"));
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();

        var answer = Json(await CompleteAsync(id, "plain"));
        var read = Json(await Adapter.GetSessionAsync(id, Agent));

        foreach (var session in new[] { answer, read })
        {
            session["status"]!.GetValue<string>().ShouldBe("complete_in_progress");
            Codes(session).ShouldBe(["payment_processing"]);
            session["messages"]![0]!["content"]!.GetValue<string>().ShouldContain("being processed");
        }
    }

    /// <summary>The bank wants the buyer to confirm the payment. An agent cannot do that, the checkout page can.</summary>
    [Fact]
    public async Task PaymentThatTheBuyerMustConfirm_LeadsToTheCheckoutPage()
    {
        GatewayAnswer = _ => Task.FromResult(new PaymentResult
        {
            Success = false,
            Status = PaymentResultStatus.RequiresAction,
            TransactionId = "tx-3ds",
            ActionRequired = new PaymentActionRequired { Type = "redirect", RedirectUrl = "https://bank.example.com/confirm" }
        });
        var id = (await CreateAsync(await SeedProductAsync()))["id"]!.GetValue<string>();

        var session = Json(await CompleteAsync(id, "plain"));

        session["status"]!.GetValue<string>().ShouldBe("requires_escalation");
        Codes(session).ShouldBe(["payment_requires_buyer"]);
        ShouldBeAWorkingLink(session["continue_url"]?.GetValue<string>());
    }
}
