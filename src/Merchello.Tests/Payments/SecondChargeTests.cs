using System.Text;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// WorldPay names a payment in its events by our reference, not by the ID checkout stored. An event about a second
/// charge must become a second payment that staff can see, and must never be taken for news about the first.
/// </summary>
[Collection("Integration Tests")]
public class SecondChargeTests : IClassFixture<ServiceTestFixture>
{
    private const string ProviderAlias = "worldpay";

    private readonly ServiceTestFixture _fixture;
    private readonly IPaymentService _payments;
    private readonly Mock<IPaymentProvider> _gateway = new();
    private int _events;

    public SecondChargeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _payments = fixture.GetService<IPaymentService>();

        _gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = ProviderAlias, DisplayName = "WorldPay" });
        _gateway.Setup(p => p.GetAvailablePaymentMethods()).Returns([]);
        _gateway
            .Setup(p => p.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync(ProviderAlias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                _gateway.Object,
                new PaymentProviderSetting { ProviderAlias = ProviderAlias, IsEnabled = true }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // Recorded by a version that kept no reference
    public async Task EventForAnotherCharge_IsRecordedAndNotedOnce(bool isReferenceKnown)
    {
        var invoice = await CreateInvoiceAsync();
        await RecordCheckoutPaymentAsync(invoice, "link-second", isReferenceKnown ? "ref-second" : null);

        await SendEventAsync(invoice, WebhookEventType.PaymentCompleted, "payL-second", "ref-second");
        (await PaidAsync(invoice)).ShouldHaveSingleItem().TransactionId.ShouldBe("link-second");

        await SendEventAsync(invoice, WebhookEventType.PaymentCompleted, "payL-first", "ref-first");
        await SendEventAsync(invoice, WebhookEventType.PaymentCompleted, "payL-first", "ref-first");

        var paid = await PaidAsync(invoice);
        paid.Select(p => p.TransactionId).ShouldBe(["link-second", "payL-first"], ignoreOrder: true);
        paid.Sum(p => p.Amount).ShouldBe(200m);
        var note = (await LoadAsync(invoice)).Notes.Where(n => n.Description!.Contains("may have paid twice")).ShouldHaveSingleItem();
        note.VisibleToCustomer.ShouldBeFalse();
        note.Description!.ShouldContain("ref-first");
    }

    [Fact]
    public async Task EventBeforeTheCheckoutAnswer_IsTheSamePayment()
    {
        var invoice = await CreateInvoiceAsync();

        await SendEventAsync(invoice, WebhookEventType.PaymentCompleted, "payL-1", "ref-1");
        await RecordCheckoutPaymentAsync(invoice, "link-1", "ref-1");
        await SendEventAsync(invoice, WebhookEventType.PaymentCompleted, "payL-1", "ref-1");

        (await PaidAsync(invoice)).ShouldHaveSingleItem().TransactionId.ShouldBe("link-1", "a refund needs the link data");
        (await LoadAsync(invoice)).Notes.ShouldNotContain(n => n.Description!.Contains("may have paid twice"));
    }

    [Fact]
    public async Task EventsThatRaceTheCheckoutAnswer_MakeOnePayment()
    {
        var invoice = await CreateInvoiceAsync();

        await Task.WhenAll(
            Task.Run(() => RecordInOwnScopeAsync(Checkout(invoice, "link-1", "ref-1"))),
            Task.Run(() => RecordInOwnScopeAsync(Event("payL-1", "ref-1"))),
            Task.Run(() => RecordInOwnScopeAsync(Event("payL-1", "ref-1"))));

        (await PaidAsync(invoice)).ShouldHaveSingleItem();

        RecordPaymentParameters Event(string transactionId, string reference) => new()
        {
            InvoiceId = invoice.Id,
            ProviderAlias = ProviderAlias,
            TransactionId = transactionId,
            GatewayReference = reference,
            WebhookEventId = $"evt-{Guid.NewGuid()}",
            Amount = 100m,
            CurrencyCode = invoice.CurrencyCode
        };
    }

    /// <summary>
    /// An event says an earlier attempt was refused, cancelled, or cancelled for a mismatch, while a later one was paid.
    /// </summary>
    [Theory]
    [InlineData(WebhookEventType.PaymentFailed)]
    [InlineData(WebhookEventType.PaymentCancelled)]
    public async Task EndOfAnEarlierAttempt_LeavesThePaidOneAlone(WebhookEventType eventType)
    {
        var invoice = await CreateInvoiceAsync();
        await RecordCheckoutPaymentAsync(invoice, "link-second", "ref-second");

        await SendEventAsync(invoice, eventType, null, "ref-first");

        (await PaidAsync(invoice)).ShouldHaveSingleItem().TransactionId.ShouldBe("link-second");
        (await _payments.GetInvoicePaymentStatusAsync(invoice.Id)).ShouldBe(InvoicePaymentStatus.Paid);
    }

    /// <summary>
    /// Of two authorized payments only the named one ends. Without the reference, both cases would end the same one.
    /// </summary>
    [Theory]
    [InlineData("ref-1", "link-1")]
    [InlineData("ref-2", "link-2")]
    public async Task CancellationOfOneOfTwoAuthorizedPayments_IsFoundByItsReference(string cancelledReference, string voidedTransactionId)
    {
        var invoice = await CreateInvoiceAsync();
        await RecordCheckoutPaymentAsync(invoice, "link-1", "ref-1", PaymentCaptureStatus.Authorized);
        await RecordCheckoutPaymentAsync(invoice, "link-2", "ref-2", PaymentCaptureStatus.Authorized);

        await SendEventAsync(invoice, WebhookEventType.PaymentCancelled, null, cancelledReference);

        (await LoadAsync(invoice)).Payments!
            .Where(p => p.CaptureStatus == PaymentCaptureStatus.Voided)
            .Select(p => p.TransactionId)
            .ShouldBe([voidedTransactionId]);
    }

    /// <summary>Control: with one authorized payment there is nothing to mix up, so this also passed before.</summary>
    [Fact]
    public async Task Control_CancellationOfTheOnlyAuthorizedPayment_VoidsIt()
    {
        var invoice = await CreateInvoiceAsync();
        await RecordCheckoutPaymentAsync(invoice, "link-1", "ref-1", PaymentCaptureStatus.Authorized);

        await SendEventAsync(invoice, WebhookEventType.PaymentCancelled, null, "ref-1");

        var payment = (await LoadAsync(invoice)).Payments!.ShouldHaveSingleItem();
        payment.CaptureStatus.ShouldBe(PaymentCaptureStatus.Voided);
        (await _payments.GetInvoicePaymentStatusAsync(invoice.Id)).ShouldNotBe(InvoicePaymentStatus.Paid);
    }

    /// <summary>
    /// The shopper is told to wait while a payment is unconfirmed. The end of an older attempt must not end that.
    /// </summary>
    [Theory]
    [InlineData("ref-older", true)]
    [InlineData("ref-running", false)]
    public async Task RefusedEvent_EndsTheWaitOnlyForItsOwnAttempt(string refusedReference, bool isStillWaiting)
    {
        var invoice = await CreateInvoiceAsync();
        await _payments.MarkInvoicePaymentUnconfirmedAsync(invoice.Id, ProviderAlias, DateTime.UtcNow, "ref-running", CancellationToken.None);

        await SendEventAsync(invoice, WebhookEventType.PaymentFailed, null, refusedReference);

        var stored = await LoadAsync(invoice);
        stored.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc).ShouldBe(isStillWaiting);
        stored.Notes.ShouldContain(n => !n.VisibleToCustomer && n.Description!.Contains("ref-running"));
    }

    private async Task<Invoice> CreateInvoiceAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 100m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    private static RecordPaymentParameters Checkout(
        Invoice invoice,
        string transactionId,
        string? reference,
        PaymentCaptureStatus status = PaymentCaptureStatus.Captured) => new()
        {
            InvoiceId = invoice.Id,
            ProviderAlias = ProviderAlias,
            TransactionId = transactionId,
            GatewayReference = reference,
            Amount = 100m,
            CurrencyCode = invoice.CurrencyCode,
            CaptureStatus = status
        };

    private async Task RecordCheckoutPaymentAsync(
        Invoice invoice,
        string transactionId,
        string? reference,
        PaymentCaptureStatus status = PaymentCaptureStatus.Captured)
    {
        var result = await _payments.RecordPaymentAsync(Checkout(invoice, transactionId, reference, status));
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task RecordInOwnScopeAsync(RecordPaymentParameters parameters)
    {
        using var scope = _fixture.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IPaymentService>().RecordPaymentAsync(parameters);
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
    }

    private async Task SendEventAsync(Invoice invoice, WebhookEventType eventType, string? transactionId, string reference)
    {
        _gateway
            .Setup(p => p.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebhookProcessingResult
            {
                Success = true,
                EventType = eventType,
                EventId = $"evt-{++_events}",
                TransactionId = transactionId ?? reference,
                GatewayReference = reference,
                InvoiceId = invoice.Id,
                Amount = 100m,
                CurrencyCode = invoice.CurrencyCode
            });
        var security = new Mock<IWebhookSecurityService>();
        security
            .Setup(s => s.TryMarkAsProcessingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        var controller = new PaymentWebhookController(
            _fixture.PaymentProviderManagerMock.Object,
            _payments,
            _fixture.GetService<IInvoiceService>(),
            security.Object,
            NullLogger<PaymentWebhookController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };

        (await controller.HandleWebhook(ProviderAlias, CancellationToken.None)).ShouldBeOfType<OkObjectResult>();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<List<Payment>> PaidAsync(Invoice invoice) =>
        (await LoadAsync(invoice)).Payments!.Where(p => p.PaymentSuccess).ToList();

    private async Task<Invoice> LoadAsync(Invoice invoice)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Payments).SingleAsync(i => i.Id == invoice.Id);
    }
}
