using Merchello.Core.Data;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Payments.Services;

[Collection("Integration Tests")]
public class PaymentServiceTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IPaymentService _paymentService;

    public PaymentServiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _paymentService = fixture.GetService<IPaymentService>();
    }

    /// <summary>
    /// Creates a PaymentService with a custom provider manager for tests needing specific provider behaviour.
    /// All other dependencies use real implementations from the fixture.
    /// </summary>
    private PaymentService CreateServiceWithCustomProvider(
        IPaymentProviderManager providerManager,
        IPaymentIdempotencyService? idempotencyService = null) =>
        new(
            providerManager,
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<PaymentFactory>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IRateLimiter>(),
            idempotencyService ?? _fixture.GetService<IPaymentIdempotencyService>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<PaymentService>.Instance);

    #region RecordPaymentAsync Tests

    [Fact]
    public async Task RecordPaymentAsync_ClearsIdempotencyMarker_AfterDurableWrite()
    {
        // Arrange
        const string idempotencyKey = "record-payment-idem-123";
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var idempotencyMock = new Mock<IPaymentIdempotencyService>();
        var service = CreateServiceWithCustomProvider(_fixture.PaymentProviderManagerMock.Object, idempotencyMock.Object);

        // Act
        var result = await service.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            TransactionId = $"txn-{Guid.NewGuid():N}",
            IdempotencyKey = idempotencyKey,
            Amount = 100m
        });

        // Assert
        result.Success.ShouldBeTrue();
        result.ResultObject.ShouldNotBeNull();
        idempotencyMock.Verify(
            x => x.CachePaymentResult(
                idempotencyKey,
                It.Is<PaymentResult>(r => r.Success)),
            Times.Once);
    }

    #endregion

    #region ProcessRefundAsync Tests

    [Fact]
    public async Task ProcessRefundAsync_RefundingARefund_ReturnsError()
    {
        // Arrange - create invoice, record payment, process a real refund
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var paymentResult = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            TransactionId = $"txn-{Guid.NewGuid()}",
            Amount = 100m
        });
        paymentResult.Success.ShouldBeTrue();
        var payment = paymentResult.ResultObject!;
        _fixture.DbContext.ChangeTracker.Clear();

        // Process a real refund
        var refundResult = await _paymentService.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = payment.Id,
            Amount = 50m,
            Reason = "Partial refund"
        });
        refundResult.Success.ShouldBeTrue();
        var refundPayment = refundResult.ResultObject!;
        _fixture.DbContext.ChangeTracker.Clear();

        // Act - try to refund the refund
        var result = await _paymentService.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = refundPayment.Id,
            Amount = 25m,
            Reason = "Test refund of refund"
        });

        // Assert
        result.ResultObject.ShouldBeNull();
        result.Messages.ShouldNotBeNull();
        result.Messages!.ShouldContain(m => m.Message != null && m.Message.Contains("Cannot refund a refund"));
    }

    [Fact]
    public async Task ProcessRefundAsync_AmountExceedsRefundable_ReturnsError()
    {
        // Arrange - create invoice, pay 100, refund 30
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var paymentResult = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            TransactionId = $"txn-{Guid.NewGuid()}",
            Amount = 100m
        });
        paymentResult.Success.ShouldBeTrue();
        var payment = paymentResult.ResultObject!;
        _fixture.DbContext.ChangeTracker.Clear();

        // Refund 30 first
        var firstRefund = await _paymentService.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = payment.Id,
            Amount = 30m,
            Reason = "First refund"
        });
        firstRefund.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        // Act - try to refund 80 when only 70 is refundable (100 - 30)
        var result = await _paymentService.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = payment.Id,
            Amount = 80m,
            Reason = "Second refund"
        });

        // Assert
        result.ResultObject.ShouldBeNull();
        result.Messages.ShouldNotBeNull();
        result.Messages!.ShouldContain(m => m.Message != null && m.Message.Contains("exceeds refundable amount"));
    }

    [Fact]
    public async Task ProcessRefundAsync_PartialRefund_ProviderDoesNotSupportPartial_ReturnsError()
    {
        // Arrange - create invoice and insert payment with a custom provider alias
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        var payment = dataBuilder.CreatePayment(invoice, amount: 100m);
        payment.PaymentProviderAlias = "no-partial-provider";
        payment.PaymentSuccess = true;
        payment.PaymentType = PaymentType.Payment;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Setup provider that supports refunds but NOT partial refunds
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "no-partial-provider",
            DisplayName = "No Partial Refund Provider",
            SupportsRefunds = true,
            SupportsPartialRefunds = false
        });

        var registered = new RegisteredPaymentProvider(providerMock.Object, null);
        var pmMock = new Mock<IPaymentProviderManager>();
        pmMock.Setup(m => m.GetProviderAsync("no-partial-provider", false, It.IsAny<CancellationToken>()))
              .ReturnsAsync(registered);

        var service = CreateServiceWithCustomProvider(pmMock.Object);

        // Act - try partial refund of 50 on 100 payment
        var result = await service.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = payment.Id,
            Amount = 50m,
            Reason = "Partial refund"
        });

        // Assert
        result.ResultObject.ShouldBeNull();
        result.Messages.ShouldNotBeNull();
        result.Messages!.ShouldContain(m => m.Message != null && m.Message.Contains("does not support partial refunds"));
    }

    #endregion

    #region GetInvoicePaymentStatusAsync Tests

    [Fact]
    public async Task GetInvoicePaymentStatusAsync_FullPayment_ReturnsPaid()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            TransactionId = $"txn-{Guid.NewGuid()}",
            Amount = 100m
        });
        _fixture.DbContext.ChangeTracker.Clear();

        // Act
        var status = await _paymentService.GetInvoicePaymentStatusAsync(invoice.Id);

        // Assert
        status.ShouldBe(InvoicePaymentStatus.Paid);
    }

    [Fact]
    public async Task GetInvoicePaymentStatusAsync_PartialPayment_ReturnsPartiallyPaid()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            TransactionId = $"txn-{Guid.NewGuid()}",
            Amount = 40m
        });
        _fixture.DbContext.ChangeTracker.Clear();

        // Act
        var status = await _paymentService.GetInvoicePaymentStatusAsync(invoice.Id);

        // Assert
        status.ShouldBe(InvoicePaymentStatus.PartiallyPaid);
    }

    [Fact]
    public async Task GetInvoicePaymentStatusAsync_FullRefund_ReturnsRefunded()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var paymentResult = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            TransactionId = $"txn-{Guid.NewGuid()}",
            Amount = 100m
        });
        paymentResult.Success.ShouldBeTrue();
        var payment = paymentResult.ResultObject!;
        _fixture.DbContext.ChangeTracker.Clear();

        var refundResult = await _paymentService.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = payment.Id,
            Amount = 100m,
            Reason = "Full refund"
        });
        refundResult.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        // Act
        var status = await _paymentService.GetInvoicePaymentStatusAsync(invoice.Id);

        // Assert
        status.ShouldBe(InvoicePaymentStatus.Refunded);
    }

    [Fact]
    public async Task GetInvoicePaymentStatusAsync_PartialRefund_ReturnsPartiallyRefunded()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var paymentResult = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            TransactionId = $"txn-{Guid.NewGuid()}",
            Amount = 100m
        });
        paymentResult.Success.ShouldBeTrue();
        var payment = paymentResult.ResultObject!;
        _fixture.DbContext.ChangeTracker.Clear();

        var refundResult = await _paymentService.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = payment.Id,
            Amount = 30m,
            Reason = "Partial refund"
        });
        refundResult.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        // Act
        var status = await _paymentService.GetInvoicePaymentStatusAsync(invoice.Id);

        // Assert
        status.ShouldBe(InvoicePaymentStatus.PartiallyRefunded);
    }

    #endregion

    #region CreditDue Integration Tests (Invoice Total Reduction / Overpayment)

    [Fact]
    public async Task CalculatePaymentStatus_InvoiceTotalReduced_SetsCreditDue()
    {
        // Arrange - Simulates product removal: invoice paid in full, then total drops
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Pay the full invoice
        await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            TransactionId = $"txn-{Guid.NewGuid()}",
            Amount = 100m
        });
        _fixture.DbContext.ChangeTracker.Clear();

        // Simulate product removal by reducing invoice total in DB
        var dbInvoice = await _fixture.DbContext.Invoices.FindAsync(invoice.Id);
        dbInvoice!.Total = 60m;
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Act - Load payments from DB and recalculate status
        var payments = await _paymentService.GetPaymentsForInvoiceAsync(invoice.Id);
        var details = _paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = 60m,
            CurrencyCode = "GBP"
        });

        // Assert
        details.Status.ShouldBe(InvoicePaymentStatus.Paid);
        details.BalanceDue.ShouldBe(0m);
        details.CreditDue.ShouldBe(40m); // 100 paid - 60 total = 40 overpaid
    }

    [Fact]
    public async Task CalculatePaymentStatus_AllProductsRemoved_CreditDueEqualsFullPayment()
    {
        // Arrange - All products removed: invoice total drops to 0
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            TransactionId = $"txn-{Guid.NewGuid()}",
            Amount = 100m
        });
        _fixture.DbContext.ChangeTracker.Clear();

        // Simulate all products removed
        var dbInvoice = await _fixture.DbContext.Invoices.FindAsync(invoice.Id);
        dbInvoice!.Total = 0m;
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Act
        var payments = await _paymentService.GetPaymentsForInvoiceAsync(invoice.Id);
        var details = _paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = 0m,
            CurrencyCode = "GBP"
        });

        // Assert
        details.Status.ShouldBe(InvoicePaymentStatus.Paid);
        details.CreditDue.ShouldBe(100m); // Full payment is credit due
    }

    [Fact]
    public async Task CalculatePaymentStatus_RefundResolvesOverpayment_CreditDueDropsToZero()
    {
        // Arrange - Pay 100, reduce total to 60, refund 40 overpayment
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var paymentResult = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            TransactionId = $"txn-{Guid.NewGuid()}",
            Amount = 100m
        });
        paymentResult.Success.ShouldBeTrue();
        var payment = paymentResult.ResultObject!;
        _fixture.DbContext.ChangeTracker.Clear();

        // Simulate product removal
        var dbInvoice = await _fixture.DbContext.Invoices.FindAsync(invoice.Id);
        dbInvoice!.Total = 60m;
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Refund the exact overpayment amount
        var refundResult = await _paymentService.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = payment.Id,
            Amount = 40m,
            Reason = "Refund for removed products"
        });
        refundResult.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        // Act - Recalculate with updated payments
        var payments = await _paymentService.GetPaymentsForInvoiceAsync(invoice.Id);
        var details = _paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = 60m,
            CurrencyCode = "GBP"
        });

        // Assert - Net payment (100-40=60) matches invoice total (60), so balanced
        details.Status.ShouldBe(InvoicePaymentStatus.PartiallyRefunded);
        details.NetPayment.ShouldBe(60m);
        details.BalanceDue.ShouldBe(0m);
        details.CreditDue.ShouldBe(0m);
    }

    [Fact]
    public async Task CalculatePaymentStatus_PartialRefundStillOverpaid_CreditDueReduced()
    {
        // Arrange - Pay 100, reduce total to 60 (40 overpaid), refund only 15
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var paymentResult = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "manual",
            TransactionId = $"txn-{Guid.NewGuid()}",
            Amount = 100m
        });
        paymentResult.Success.ShouldBeTrue();
        var payment = paymentResult.ResultObject!;
        _fixture.DbContext.ChangeTracker.Clear();

        // Simulate product removal
        var dbInvoice = await _fixture.DbContext.Invoices.FindAsync(invoice.Id);
        dbInvoice!.Total = 60m;
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Partial refund — not enough to resolve overpayment
        var refundResult = await _paymentService.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = payment.Id,
            Amount = 15m,
            Reason = "Partial refund"
        });
        refundResult.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        // Act
        var payments = await _paymentService.GetPaymentsForInvoiceAsync(invoice.Id);
        var details = _paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = 60m,
            CurrencyCode = "GBP"
        });

        // Assert - Net payment (100-15=85) still exceeds total (60), credit due = 25
        details.Status.ShouldBe(InvoicePaymentStatus.PartiallyRefunded);
        details.NetPayment.ShouldBe(85m);
        details.BalanceDue.ShouldBe(0m);
        details.CreditDue.ShouldBe(25m);
    }

    #endregion

    #region CreatePaymentSessionAsync Tests

    [Fact]
    public async Task CreatePaymentSessionAsync_ProviderNotEnabled_ReturnsFailedResult()
    {
        // Arrange - the fixture's provider manager only knows "manual",
        // so "disabled-provider" will return null
        var result = await _paymentService.CreatePaymentSessionAsync(
            new CreatePaymentSessionParameters
            {
                InvoiceId = Guid.NewGuid(),
                ProviderAlias = "disabled-provider",
                ReturnUrl = "https://return.url",
                CancelUrl = "https://cancel.url"
            });

        // Assert
        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNull();
        result.ErrorMessage!.ShouldContain("not available or not enabled");
    }

    #endregion

    #region Cross-Invoice Idempotency & Concurrency Regression Tests (FIN-01 / ASYNC-02)

    [Fact]
    public async Task ProcessPaymentAsync_CrossInvoiceIdempotencyKeyReplay_FailsClosed()
    {
        // Arrange
        const string sharedKey = "idem-cross-invoice-replay-1";
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoiceA = dataBuilder.CreateInvoice(total: 10m);
        var invoiceB = dataBuilder.CreateInvoice(total: 500m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "replay-test",
            DisplayName = "Replay Test Provider"
        });
        providerMock.Setup(x => x.GetAvailablePaymentMethods()).Returns([]);
        providerMock
            .Setup(x => x.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessPaymentRequest req, CancellationToken _) =>
                PaymentResult.Completed($"txn-{Guid.NewGuid():N}", req.Amount ?? 0m));

        var pmMock = new Mock<IPaymentProviderManager>();
        pmMock
            .Setup(x => x.GetProviderAsync("replay-test", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = "replay-test",
                DisplayName = "Replay Test Provider",
                IsEnabled = true
            }));

        var service = CreateServiceWithCustomProvider(pmMock.Object);

        // Act 1: pay Invoice A with sharedKey
        var payA = await service.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceA.Id,
            ProviderAlias = "replay-test",
            Amount = 10m,
            IdempotencyKey = sharedKey
        });
        payA.Success.ShouldBeTrue();
        payA.ResultObject.ShouldNotBeNull();
        payA.ResultObject.InvoiceId.ShouldBe(invoiceA.Id);

        // Act 2: replay same sharedKey against Invoice B
        var payB = await service.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceB.Id,
            ProviderAlias = "replay-test",
            Amount = 500m,
            IdempotencyKey = sharedKey
        });

        // Assert: must fail closed and never return Invoice A's payment
        payB.Success.ShouldBeFalse();
        payB.ResultObject.ShouldBeNull();
        payB.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("different invoice", StringComparison.OrdinalIgnoreCase));
        providerMock.Verify(x => x.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RecordPaymentAsync_CrossInvoiceCollisions_RejectTransactionIdempotencyAndWebhookIds()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoiceA = dataBuilder.CreateInvoice(total: 50m);
        var invoiceB = dataBuilder.CreateInvoice(total: 50m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var first = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoiceA.Id,
            ProviderAlias = "stripe",
            TransactionId = "pi_cross_invoice_1",
            IdempotencyKey = "idem_cross_record_1",
            WebhookEventId = "evt_cross_record_1",
            Amount = 50m
        });
        first.Success.ShouldBeTrue();
        first.ResultObject.ShouldNotBeNull();

        // Act & Assert: colliding TransactionId on Invoice B
        var txnCollision = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoiceB.Id,
            ProviderAlias = "stripe",
            TransactionId = "pi_cross_invoice_1",
            Amount = 50m
        });
        txnCollision.Success.ShouldBeFalse();
        txnCollision.ResultObject.ShouldBeNull();

        // Act & Assert: colliding IdempotencyKey on Invoice B
        var idemCollision = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoiceB.Id,
            ProviderAlias = "stripe",
            TransactionId = "pi_distinct_2",
            IdempotencyKey = "idem_cross_record_1",
            Amount = 50m
        });
        idemCollision.Success.ShouldBeFalse();
        idemCollision.ResultObject.ShouldBeNull();

        // Act & Assert: colliding WebhookEventId on Invoice B
        var webhookCollision = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoiceB.Id,
            ProviderAlias = "stripe",
            TransactionId = "pi_distinct_3",
            WebhookEventId = "evt_cross_record_1",
            Amount = 50m
        });
        webhookCollision.Success.ShouldBeFalse();
        webhookCollision.ResultObject.ShouldBeNull();

        // Same-invoice replay still succeeds idempotently
        var sameInvoiceReplay = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoiceA.Id,
            ProviderAlias = "stripe",
            TransactionId = "pi_cross_invoice_1",
            Amount = 50m
        });
        sameInvoiceReplay.Success.ShouldBeTrue();
        sameInvoiceReplay.ResultObject.ShouldNotBeNull();
        sameInvoiceReplay.ResultObject.Id.ShouldBe(first.ResultObject.Id);
    }

    [Fact]
    public async Task RefundAndManualOperations_CrossEntityIdempotencyCollisions_FailClosed()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoiceA = dataBuilder.CreateInvoice(total: 100m);
        var invoiceB = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Record manual payment on Invoice A with key-manual-pay
        var manualPayA = await _paymentService.RecordManualPaymentAsync(new RecordManualPaymentParameters
        {
            InvoiceId = invoiceA.Id,
            Amount = 100m,
            PaymentMethod = "Cash",
            IdempotencyKey = "idem-manual-pay-a"
        });
        manualPayA.Success.ShouldBeTrue();
        manualPayA.ResultObject.ShouldNotBeNull();

        // Replay same manual payment key on Invoice B -> must fail closed
        var manualPayB = await _paymentService.RecordManualPaymentAsync(new RecordManualPaymentParameters
        {
            InvoiceId = invoiceB.Id,
            Amount = 100m,
            PaymentMethod = "Cash",
            IdempotencyKey = "idem-manual-pay-a"
        });
        manualPayB.Success.ShouldBeFalse();
        manualPayB.ResultObject.ShouldBeNull();

        // Pay Invoice B so we have two distinct original payments
        var payB = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoiceB.Id,
            ProviderAlias = "manual",
            TransactionId = $"txn-b-{Guid.NewGuid():N}",
            Amount = 100m
        });
        payB.Success.ShouldBeTrue();
        payB.ResultObject.ShouldNotBeNull();

        // Process refund on Payment A with key-refund-a
        var refundA = await _paymentService.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = manualPayA.ResultObject.Id,
            Amount = 20m,
            Reason = "Refund A",
            IdempotencyKey = "idem-refund-a"
        });
        refundA.Success.ShouldBeTrue();
        refundA.ResultObject.ShouldNotBeNull();

        // Replay same refund idempotency key on Payment B via ProcessRefundAsync -> must fail closed
        var crossProcessRefund = await _paymentService.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = payB.ResultObject.Id,
            Amount = 20m,
            Reason = "Refund B",
            IdempotencyKey = "idem-refund-a"
        });
        crossProcessRefund.Success.ShouldBeFalse();
        crossProcessRefund.ResultObject.ShouldBeNull();

        // Record manual refund on Payment A with key-manual-refund-a
        var manualRefundA = await _paymentService.RecordManualRefundAsync(new RecordManualRefundParameters
        {
            PaymentId = manualPayA.ResultObject.Id,
            Amount = 10m,
            Reason = "Manual Refund A",
            IdempotencyKey = "idem-manual-refund-a"
        });
        manualRefundA.Success.ShouldBeTrue();
        manualRefundA.ResultObject.ShouldNotBeNull();

        // Replay same manual refund key on Payment B -> must fail closed
        var crossManualRefund = await _paymentService.RecordManualRefundAsync(new RecordManualRefundParameters
        {
            PaymentId = payB.ResultObject.Id,
            Amount = 10m,
            Reason = "Manual Refund B",
            IdempotencyKey = "idem-manual-refund-a"
        });
        crossManualRefund.Success.ShouldBeFalse();
        crossManualRefund.ResultObject.ShouldBeNull();
    }

    [Fact]
    public async Task ProcessPaymentAsync_ConcurrentCallsWithNullIdempotencyKey_InvokesProviderOnce()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 75m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var providerCalls = 0;
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "concurrent-test",
            DisplayName = "Concurrent Test Provider"
        });
        providerMock.Setup(x => x.GetAvailablePaymentMethods()).Returns([]);
        providerMock
            .Setup(x => x.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProcessPaymentRequest req, CancellationToken ct) =>
            {
                Interlocked.Increment(ref providerCalls);
                await Task.Delay(75, ct);
                return PaymentResult.Completed($"txn-concurrent-{Guid.NewGuid():N}", req.Amount ?? 75m);
            });

        var pmMock = new Mock<IPaymentProviderManager>();
        pmMock
            .Setup(x => x.GetProviderAsync("concurrent-test", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = "concurrent-test",
                DisplayName = "Concurrent Test Provider",
                IsEnabled = true
            }));

        var service = CreateServiceWithCustomProvider(pmMock.Object);

        // Act: two concurrent charges against the same invoice with null idempotency key
        var task1 = Task.Run(() => service.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "concurrent-test",
            Amount = 75m,
            IdempotencyKey = null
        }));
        var task2 = Task.Run(() => service.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "concurrent-test",
            Amount = 75m,
            IdempotencyKey = null
        }));

        var results = await Task.WhenAll(task1, task2);

        // Assert: provider invoked exactly once; one succeeds and the second fails cleanly as already paid
        providerCalls.ShouldBe(1);
        results.Count(r => r.Success).ShouldBe(1);
        results.Count(r => !r.Success).ShouldBe(1);
        results.Single(r => !r.Success).Messages
            .ShouldContain(m => m.Message != null && m.Message.Contains("already been paid", StringComparison.OrdinalIgnoreCase));
    }

    #endregion
}
