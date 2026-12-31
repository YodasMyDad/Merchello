using Merchello.Core.Accounting.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// Saving what happened to a payment loses a deadlock. It is saved again, once, and the gateway is not asked again.
/// </summary>
[Collection("Integration Tests")]
public class PaymentAfterDeadlockTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly RecordingNotificationPublisher _publisher;
    private int _gatewayCalls;

    public PaymentAfterDeadlockTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        fixture.ResetDatabase();
        fixture.ResetMocks();
        _publisher = new RecordingNotificationPublisher(fixture.GetService<IMerchelloNotificationPublisher>());
    }

    [Fact]
    public async Task ACapture_IsRecordedWithTheAmountThatWasTaken()
    {
        var payment = await AddPaymentAsync(PaymentCaptureStatus.Authorized);

        var result = await RunAsync("UPDATE", p => p.CapturePaymentAsync(new CapturePaymentParameters { PaymentId = payment.Id, Amount = 60m }));

        result.Success.ShouldBeTrue();
        _gatewayCalls.ShouldBe(1);
        var saved = await LoadAsync(payment.Id);
        (saved.CaptureStatus, saved.Amount).ShouldBe((PaymentCaptureStatus.Captured, 60m));
        _publisher.Published.OfType<PaymentCapturedNotification>().ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AVoid_IsRecorded(bool isManual)
    {
        var payment = await AddPaymentAsync(PaymentCaptureStatus.Authorized);

        var result = await RunAsync("UPDATE", p => p.VoidAuthorizationAsync(new VoidPaymentParameters { PaymentId = payment.Id, IsManualVoid = isManual, Reason = "Test" }));

        result.Success.ShouldBeTrue();
        _gatewayCalls.ShouldBe(isManual ? 0 : 1);
        var saved = await LoadAsync(payment.Id);
        saved.CaptureStatus.ShouldBe(PaymentCaptureStatus.Voided);
        saved.Description!.Split("Voided:").Length.ShouldBe(2);
        _publisher.Published.OfType<PaymentVoidedNotification>().ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("gateway")]
    [InlineData("staff")]
    [InlineData("webhook")]
    public async Task ARefund_IsRecordedOnce(string recordedBy)
    {
        var payment = await AddPaymentAsync(PaymentCaptureStatus.Captured);

        await RunAsync("INSERT", async p => recordedBy switch
        {
            "gateway" => (await p.ProcessRefundAsync(new ProcessRefundParameters { PaymentId = payment.Id, Amount = 30m, Reason = "Test" })).Success,
            "staff" => (await p.RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = payment.Id, Amount = 30m, Reason = "Test" })).Success,
            _ => (await p.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
            {
                ProviderAlias = "gw",
                RefundTransactionId = "re_1",
                OriginalTransactionId = "tx_1",
                Amount = 30m,
                WebhookEventId = "evt_1"
            })).Success
        });

        _gatewayCalls.ShouldBe(recordedBy == "gateway" ? 1 : 0);
        await using var db = _fixture.CreateDbContext();
        (await db.Payments.SingleAsync(p => p.ParentPaymentId == payment.Id)).Amount.ShouldBe(-30m);
        _publisher.Published.OfType<PaymentRefundedNotification>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ALostDispute_IsRecordedOnce()
    {
        var payment = await AddPaymentAsync(PaymentCaptureStatus.Captured);

        var result = await RunAsync("INSERT", p => p.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "gw",
            DisputeId = "dp_1",
            OriginalTransactionId = "tx_1",
            IsResolved = true,
            Outcome = "lost",
            WebhookEventId = "evt_1"
        }));

        result.Success.ShouldBeTrue();
        await using var db = _fixture.CreateDbContext();
        (await db.Payments.SingleAsync(p => p.ParentPaymentId == payment.Id)).PaymentType.ShouldBe(PaymentType.Chargeback);
        _publisher.Published.OfType<PaymentDisputeResolvedNotification>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ACancelledAuthorization_IsRecordedOnce()
    {
        var payment = await AddPaymentAsync(PaymentCaptureStatus.Authorized);

        await RunAsync("UPDATE", p => p.RecordPaymentFailureAsync(new RecordPaymentFailureParameters
        {
            ProviderAlias = "gw",
            TransactionId = "tx_1",
            IsCancelled = true,
            WebhookEventId = "evt_1"
        }));

        (await LoadAsync(payment.Id)).CaptureStatus.ShouldBe(PaymentCaptureStatus.Voided);
        _publisher.Published.OfType<PaymentVoidedNotification>().ShouldHaveSingleItem();
    }

    /// <summary>With a handler that sees the payment first, it is saved in a second write.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APaymentByStaff_IsRecordedOnce(bool isBatch)
    {
        var data = _fixture.CreateDataBuilder();
        List<Guid> ids = [data.CreateInvoice(total: 10m).Id];
        if (isBatch)
        {
            ids.Add(data.CreateInvoice(total: 10m).Id);
        }

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var isSaved = await RunAsync("INSERT", async p => isBatch
            ? await p.BatchMarkAsPaidAsync(new BatchMarkAsPaidParameters { InvoiceIds = ids, PaymentMethod = "Cash" }) is { Success: true, Messages.Count: 1, ResultObject.Count: 2 }
            : (await p.RecordManualPaymentAsync(new RecordManualPaymentParameters { InvoiceId = ids[0], Amount = 10m, PaymentMethod = "Cash" })).Success);

        isSaved.ShouldBeTrue();
        await using var db = _fixture.CreateDbContext();
        (await db.Payments.Select(p => p.InvoiceId).ToListAsync()).ShouldBe(ids, ignoreOrder: true);
        (await db.Invoices.CountAsync()).ShouldBe(ids.Count);
        _publisher.Published.OfType<PaymentCreatedNotification>().Count().ShouldBe(ids.Count);
    }

    private async Task<Payment> AddPaymentAsync(PaymentCaptureStatus status)
    {
        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 100m);
        var payment = data.CreatePayment(invoice, 100m, invoice.CurrencyCode);
        payment.PaymentProviderAlias = "gw";
        payment.TransactionId = "tx_1";
        payment.CaptureStatus = status;
        payment.AuthorizedAmount = 100m;
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return payment;
    }

    private async Task<T> RunAsync<T>(string verb, Func<PaymentService, Task<T>> run)
    {
        var gateway = new Mock<IPaymentProvider>();
        gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "gw",
            DisplayName = "Gateway",
            SupportsAuthAndCapture = true,
            SupportsRefunds = true,
            SupportsPartialRefunds = true
        });
        gateway.Setup(p => p.CapturePaymentAsync("tx_1", It.IsAny<decimal?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback(() => _gatewayCalls++)
            .ReturnsAsync(PaymentCaptureResult.Successful("tx_1", 60m));
        gateway.Setup(p => p.VoidPaymentAsync("tx_1", It.IsAny<CancellationToken>()))
            .Callback(() => _gatewayCalls++)
            .ReturnsAsync(PaymentVoidResult.Successful("tx_1"));
        gateway.Setup(p => p.RefundPaymentAsync(It.IsAny<RefundRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => _gatewayCalls++)
            .ReturnsAsync(RefundResult.Successful("re_1", 30m));
        _fixture.PaymentProviderManagerMock.Setup(x => x.GetProviderAsync("gw", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                gateway.Object, new PaymentProviderSetting { ProviderAlias = "gw", DisplayName = "Gateway", IsEnabled = true }));
        var deadlock = new DeadlockOnce("merchelloPayments", verb);
        using var scope = _fixture.CreateScope();
        var payments = ActivatorUtilities.CreateInstance<PaymentService>(
            scope.ServiceProvider, InterceptedScopeProviderFactory.Create(_fixture, deadlock), _publisher);

        var result = await run(payments);

        deadlock.Count.ShouldBe(1);
        return result;
    }

    private async Task<Payment> LoadAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Payments.AsNoTracking().SingleAsync(p => p.Id == id);
    }
}
