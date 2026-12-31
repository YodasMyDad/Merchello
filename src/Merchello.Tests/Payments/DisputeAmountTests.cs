using System.Text.Json;
using Merchello.Automate.Bridge;
using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Payments;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Notifications.Handlers;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Webhooks.Handlers;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// A dispute can be about a part of the payment, and a gateway can report it in another currency. Everything that names the
/// amount then has to name the part, with the right currency.
/// </summary>
[Collection("Integration Tests")]
public class DisputeAmountTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly RecordingNotificationPublisher _published;
    private readonly PaymentService _payments;

    public DisputeAmountTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _published = new RecordingNotificationPublisher(fixture.GetService<IMerchelloNotificationPublisher>());
        _payments = ActivatorUtilities.CreateInstance<PaymentService>(fixture.ServiceProvider, _published);
    }

    [Theory]
    [InlineData("GBP", "GBP")]
    [InlineData("gbp", "GBP")]
    [InlineData("EUR", "EUR")]
    [InlineData(null, "EUR")]
    public async Task TimelineAndWebhooks_NameTheCurrencyThatTheGatewayReported(string? currencyCode, string expectedCurrency)
    {
        var payment = await CreatePaymentAsync(192.24m, "EUR", amountInStoreCurrency: 163.40m);

        var (opened, resolved) = await DisputeAsync(payment, 163.40m, currencyCode);

        await ActivatorUtilities.CreateInstance<InvoiceTimelineHandler>(_fixture.ServiceProvider).HandleAsync(opened, CancellationToken.None);
        var expectedAmount = _fixture.GetService<ICurrencyService>().FormatAmount(163.40m, expectedCurrency);
        (await GetNotesAsync(payment)).ShouldContain($"Dispute opened (dp_1) for {expectedAmount}");
        (await GetWebhookAsync(h => h.HandleAsync(opened, CancellationToken.None))).ShouldBe((163.40m, expectedCurrency));
        (await GetWebhookAsync(h => h.HandleAsync(resolved, CancellationToken.None))).ShouldBe((163.40m, expectedCurrency));
        var trigger = await GetTriggerOutputAsync(opened);
        (trigger.Amount, trigger.CurrencyCode).ShouldBe((163.40m, expectedCurrency));
        var resolvedEvent = (await GetBridgedAsync(h => h.HandleAsync(resolved, CancellationToken.None)))
            .ShouldBeOfType<MerchelloAutomatePaymentDisputeResolvedNotification>();
        (resolvedEvent.Amount, resolvedEvent.CurrencyCode).ShouldBe((163.40m, expectedCurrency));
    }

    /// <summary>Without an amount the whole payment is meant, and that is in the currency of the payment.</summary>
    [Fact]
    public async Task DisputeWithoutAnAmount_IsAboutTheWholePayment()
    {
        var payment = await CreatePaymentAsync(192.24m, "EUR", amountInStoreCurrency: 163.40m);

        var (opened, _) = await DisputeAsync(payment, null, "GBP");

        (await GetWebhookAsync(h => h.HandleAsync(opened, CancellationToken.None))).ShouldBe((192.24m, "EUR"));
        var trigger = await GetTriggerOutputAsync(opened);
        (trigger.Amount, trigger.CurrencyCode, trigger.AmountInStoreCurrency).ShouldBe((192.24m, "EUR", 163.40m));
    }

    [Theory]
    [InlineData("GBP", 500, 10, "GBP", 10)]
    [InlineData("EUR", 400, 10, "EUR", 8)] // €500 paid £400
    [InlineData("EUR", 400, 10, null, 8)]
    [InlineData("EUR", 400, 10, "GBP", 10)] // Reported in the currency of the store
    [InlineData("EUR", 400, 11, "USD", 8)] // Reported in the currency of the payout, which was $550
    [InlineData("EUR", 400, 10, "JPY", 400)] // Nobody knows the rate, so at most the whole payment
    public async Task DisputeOfAPart_StartsAFlowByThatPart(
        string paymentCurrency,
        int paymentInStoreCurrency,
        int disputed,
        string? disputeCurrency,
        int expectedInStoreCurrency)
    {
        var payment = await CreatePaymentAsync(500m, paymentCurrency, paymentInStoreCurrency, settlementCurrency: "USD", settlementAmount: 550m);

        var (opened, _) = await DisputeAsync(payment, disputed, disputeCurrency);

        var output = await GetTriggerOutputAsync(opened);
        (output.Amount, output.CurrencyCode).ShouldBe((disputed, disputeCurrency ?? paymentCurrency));
        (output.AmountInStoreCurrency, output.StoreCurrencyCode).ShouldBe((expectedInStoreCurrency, "GBP"));
        ITrigger trigger = CreateTrigger();
        trigger.CanHandle(output, new PaymentDisputeOpenedTriggerSettings { MinAmountInStoreCurrency = expectedInStoreCurrency }).ShouldBeTrue();
        trigger.CanHandle(output, new PaymentDisputeOpenedTriggerSettings { MinAmountInStoreCurrency = expectedInStoreCurrency + 1 }).ShouldBeFalse();
    }

    private async Task<Payment> CreatePaymentAsync(
        decimal amount,
        string currencyCode,
        decimal amountInStoreCurrency,
        string? settlementCurrency = null,
        decimal? settlementAmount = null)
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: amount);
        invoice.CurrencyCode = currencyCode;
        invoice.StoreCurrencyCode = "GBP";
        invoice.PricingExchangeRate = amountInStoreCurrency / amount;
        var payment = builder.CreatePayment(invoice, amount: amount);
        payment.PaymentProviderAlias = "stripe";
        payment.TransactionId = "pi_disputed";
        payment.CurrencyCode = currencyCode;
        payment.AmountInStoreCurrency = amountInStoreCurrency;
        payment.SettlementCurrencyCode = settlementCurrency;
        payment.SettlementAmount = settlementAmount;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return payment;
    }

    private async Task<(PaymentDisputeOpenedNotification Opened, PaymentDisputeResolvedNotification Resolved)> DisputeAsync(
        Payment payment,
        decimal? amount,
        string? currencyCode)
    {
        foreach (var outcome in new[] { null, "lost" })
        {
            (await _payments.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
            {
                ProviderAlias = "stripe",
                DisputeId = "dp_1",
                OriginalTransactionId = payment.TransactionId!,
                InvoiceId = payment.InvoiceId,
                IsResolved = outcome != null,
                Outcome = outcome,
                Amount = amount,
                CurrencyCode = currencyCode
            })).Success.ShouldBeTrue();
            _fixture.DbContext.ChangeTracker.Clear();
        }

        return (_published.Published.OfType<PaymentDisputeOpenedNotification>().Single(),
            _published.Published.OfType<PaymentDisputeResolvedNotification>().Single());
    }

    private async Task<List<string>> GetNotesAsync(Payment payment)
    {
        await using var db = _fixture.CreateDbContext();
        var invoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == payment.InvoiceId);
        return invoice.Notes.Select(n => n.Description ?? string.Empty).ToList();
    }

    private static async Task<(decimal Amount, string? CurrencyCode)> GetWebhookAsync(Func<WebhookNotificationHandler, Task> handleAsync)
    {
        var payloads = new List<JsonElement>();
        var webhooks = new Mock<IWebhookService>();
        webhooks.Setup(s => s.QueueDeliveryAsync(
                It.IsAny<string>(), It.IsAny<object>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback<string, object, Guid?, string?, CancellationToken>((_, payload, _, _, _) =>
                payloads.Add(JsonSerializer.SerializeToElement(payload)))
            .ReturnsAsync(Guid.NewGuid());

        await handleAsync(new WebhookNotificationHandler(
            webhooks.Object,
            Options.Create(new WebhookSettings()),
            NullLogger<WebhookNotificationHandler>.Instance));

        var sent = payloads.ShouldHaveSingleItem();
        return (sent.GetProperty("Amount").GetDecimal(), sent.GetProperty("CurrencyCode").GetString());
    }

    private async Task<PaymentDisputeOpenedTriggerOutput> GetTriggerOutputAsync(PaymentDisputeOpenedNotification notification)
    {
        var bridged = (await GetBridgedAsync(h => h.HandleAsync(notification, CancellationToken.None)))
            .ShouldBeOfType<MerchelloAutomatePaymentDisputeOpenedNotification>();
        return CreateTrigger().MapEvent(bridged).ShouldHaveSingleItem()
            .ShouldBeOfType<TriggerEvent<PaymentDisputeOpenedTriggerOutput>>().Output;
    }

    private async Task<INotification> GetBridgedAsync(Func<MerchelloAutomateNotificationBridgeHandler, Task> handleAsync)
    {
        var bridged = new List<INotification>();
        var eventAggregator = new Mock<IEventAggregator>();
        eventAggregator
            .Setup(e => e.PublishAsync(It.IsAny<INotification>(), It.IsAny<CancellationToken>()))
            .Callback<INotification, CancellationToken>((n, _) => bridged.Add(n))
            .Returns(Task.CompletedTask);

        await handleAsync(new MerchelloAutomateNotificationBridgeHandler(
            eventAggregator.Object,
            _fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<IOptionsMonitor<MerchelloAutomateOptions>>(o => o.CurrentValue == new MerchelloAutomateOptions { Enabled = true }),
            NullLogger<MerchelloAutomateNotificationBridgeHandler>.Instance));

        return bridged.ShouldHaveSingleItem();
    }

    private static PaymentDisputeOpenedTrigger CreateTrigger() =>
        new(new TriggerInfrastructure(Mock.Of<IEditableModelResolver>()));
}
