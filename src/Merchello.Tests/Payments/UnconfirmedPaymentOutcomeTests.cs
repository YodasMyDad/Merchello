using System.Text;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// A payment attempt that ends without a verdict from the gateway may still have charged the shopper, so it must stay
/// distinguishable from a decline, and a split-tender order must still settle when only the webhook comes back.
/// </summary>
[Collection("Integration Tests")]
public class UnconfirmedPaymentOutcomeTests : IClassFixture<ServiceTestFixture>
{
    private const string ProviderAlias = "test-gateway";

    private readonly ServiceTestFixture _fixture;
    private readonly IPaymentService _paymentService;
    private readonly IInvoiceService _invoiceService;
    private readonly IGiftCardService _giftCardService;
    private readonly Mock<IPaymentProvider> _provider = new();

    public UnconfirmedPaymentOutcomeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _paymentService = fixture.GetService<IPaymentService>();
        _invoiceService = fixture.GetService<IInvoiceService>();
        _giftCardService = fixture.GetService<IGiftCardService>();

        _provider.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = ProviderAlias, DisplayName = "Test gateway" });
        _provider.Setup(p => p.GetAvailablePaymentMethods()).Returns([]);
        _fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync(ProviderAlias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                _provider.Object,
                new PaymentProviderSetting { ProviderAlias = ProviderAlias, IsEnabled = true }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessPaymentAsync_OutcomeUnknown_FlagsTheInvoiceOnceAndAsksTheGatewayAgainForTheSameKey(bool isThrown)
    {
        var invoice = await CreateInvoiceAsync();
        var attempts = 0;
        _provider
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++attempts > 2 ? PaymentResult.Completed("txn-1", 100m)
                : isThrown ? throw new HttpRequestException("Connection reset")
                : PaymentResult.TransientFailure("Timed out"));

        var first = await ProcessAsync(invoice.Id, "key-unknown");
        var second = await ProcessAsync(invoice.Id, "key-unknown");

        foreach (var unknown in new[] { first, second })
        {
            unknown.Success.ShouldBeFalse();
            unknown.ResultObject!.PaymentResult!.IsTransientFailure.ShouldBeTrue();
        }

        var flagged = await ReloadAsync(invoice.Id);
        flagged.ExtendedData.ShouldContainKey(Constants.ExtendedDataKeys.PendingPaymentProviderAlias);
        flagged.Notes.Count(n => n.Description!.Contains("may have been charged")).ShouldBe(1);
        flagged.Notes.ShouldAllBe(n => !n.VisibleToCustomer);

        var third = await ProcessAsync(invoice.Id, "key-unknown");

        third.Success.ShouldBeTrue();
        attempts.ShouldBe(3);
        (await _paymentService.GetInvoicePaymentStatusAsync(invoice.Id)).ShouldBe(InvoicePaymentStatus.Paid);
    }

    [Fact]
    public async Task ProcessPaymentAsync_Decline_IsNotFlaggedAsUnconfirmed()
    {
        var invoice = await CreateInvoiceAsync();
        _provider
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentResult.Failed("Card declined", "card_declined"));

        var declined = await ProcessAsync(invoice.Id, "key-declined");

        declined.Success.ShouldBeFalse();
        declined.ResultObject!.PaymentResult!.IsTransientFailure.ShouldBeFalse();
        declined.ResultObject.PaymentResult.ErrorMessage.ShouldBe("Card declined");
        (await ReloadAsync(invoice.Id)).Notes.ShouldNotContain(n => n.Description!.Contains("may have been charged"));
    }

    [Fact]
    public async Task Webhook_ShopperNeverReturned_RedeemsThePinProtectedGiftCardShareExactlyOnce()
    {
        var invoice = await CreateInvoiceAsync();
        var card = await CreateGiftCardAsync(50m, pin: "4821");
        await ReserveAsync(invoice, card, 30m);

        await SendPaidWebhookAsync(invoice.Id, 70m, "evt-1");
        await SendPaidWebhookAsync(invoice.Id, 70m, "evt-2");

        (await _paymentService.GetInvoicePaymentStatusAsync(invoice.Id)).ShouldBe(InvoicePaymentStatus.Paid);
        (await _giftCardService.GetGiftCardAsync(card.Id))!.CurrentBalance.ShouldBe(20m);
        (await _paymentService.GetPaymentsForInvoiceAsync(invoice.Id)).Count().ShouldBe(2);
    }

    [Theory]
    [InlineData(50)] // A deposit, not the charge the coverage was reserved for
    [InlineData(100)] // Paid in full some other way
    public async Task Webhook_PaymentTheCoverageWasNotReservedFor_LeavesTheGiftCardAlone(int amount)
    {
        var invoice = await CreateInvoiceAsync();
        var card = await CreateGiftCardAsync(50m);
        await ReserveAsync(invoice, card, 30m);

        await SendPaidWebhookAsync(invoice.Id, amount, "evt-1");

        (await _giftCardService.GetGiftCardAsync(card.Id))!.CurrentBalance.ShouldBe(50m);
    }

    [Fact]
    public async Task SettleSavedCoverage_InvoiceCancelledAfterPayment_LeavesTheGiftCardAlone()
    {
        var invoice = await CreateInvoiceAsync();
        var card = await CreateGiftCardAsync(50m);
        (await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = ProviderAlias,
            TransactionId = "txn-1",
            Amount = 70m
        })).Success.ShouldBeTrue();
        await ReserveAsync(invoice, card, 30m);
        var cancelled = await ReloadAsync(invoice.Id);
        cancelled.IsCancelled = true;

        await CheckoutGiftCardHelper.SettleSavedCoverageAsync(
            _giftCardService,
            _paymentService,
            NullLogger.Instance,
            cancelled,
            CancellationToken.None);

        (await _giftCardService.GetGiftCardAsync(card.Id))!.CurrentBalance.ShouldBe(50m);
    }

    [Fact]
    public async Task SaveCoverage_WithoutGiftCards_ClearsWhatAnEarlierAttemptReserved()
    {
        var invoice = await CreateInvoiceAsync();
        await ReserveAsync(invoice, await CreateGiftCardAsync(50m), 30m);

        await CheckoutGiftCardHelper.SaveCoverageAsync(_invoiceService, await ReloadAsync(invoice.Id), [], CancellationToken.None);

        (await ReloadAsync(invoice.Id)).ExtendedData.ShouldNotContainKey(Constants.ExtendedDataKeys.PendingGiftCardCoverage);
    }

    [Fact]
    public async Task RedeemAsync_PinProtectedCard_StillNeedsThePinUnlessItWasAlreadyVerified()
    {
        var card = await CreateGiftCardAsync(50m, pin: "4821");
        var parameters = new RedeemGiftCardParameters { Code = card.Code, Amount = 10m, CurrencyCode = card.CurrencyCode };

        (await _giftCardService.RedeemAsync(parameters)).Success.ShouldBeFalse();
        parameters.IsPinPreVerified = true;
        (await _giftCardService.RedeemAsync(parameters)).Success.ShouldBeTrue();
    }

    private async Task<Invoice> CreateInvoiceAsync()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    private async Task<Invoice> ReloadAsync(Guid invoiceId)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoiceId);
    }

    private async Task<GiftCard> CreateGiftCardAsync(decimal balance, string? pin = null)
    {
        var created = await _giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = balance,
            CurrencyCode = "GBP",
            Pin = pin,
            ActivateImmediately = true
        });
        created.Success.ShouldBeTrue();
        return created.ResultObject!;
    }

    private Task ReserveAsync(Invoice invoice, GiftCard card, decimal amount)
    {
        invoice.CurrencyCode.ShouldBe(card.CurrencyCode);
        return CheckoutGiftCardHelper.SaveCoverageAsync(
            _invoiceService,
            invoice,
            [new CheckoutGiftCardHelper.GiftCardCoverage(card.Id, amount)],
            CancellationToken.None);
    }

    private Task<Core.Shared.Models.CrudResult<Payment>> ProcessAsync(Guid invoiceId, string idempotencyKey) =>
        _paymentService.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = ProviderAlias,
            Amount = 100m,
            IdempotencyKey = idempotencyKey
        });

    private async Task SendPaidWebhookAsync(Guid invoiceId, decimal amount, string eventId)
    {
        _provider
            .Setup(p => p.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _provider
            .Setup(p => p.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(WebhookProcessingResult.Successful(
                WebhookEventType.PaymentCompleted,
                transactionId: "txn-webhook",
                invoiceId: invoiceId,
                amount: amount,
                eventId: eventId));
        var security = new Mock<IWebhookSecurityService>();
        security
            .Setup(s => s.TryMarkAsProcessingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));

        var controller = new PaymentWebhookController(
            _fixture.PaymentProviderManagerMock.Object,
            _paymentService,
            _invoiceService,
            security.Object,
            NullLogger<PaymentWebhookController>.Instance,
            giftCardService: _giftCardService)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };

        (await controller.HandleWebhook(ProviderAlias, CancellationToken.None)).ShouldBeOfType<OkObjectResult>();
        _fixture.DbContext.ChangeTracker.Clear();
    }
}
