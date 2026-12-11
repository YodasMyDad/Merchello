using Merchello.Controllers;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Handlers;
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
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using System.Net;
using System.Text;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Payments.Services;

[Collection("Integration Tests")]
public class PaymentCaptureAndWebhookReconciliationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IPaymentService _paymentService;
    private readonly IInvoiceService _invoiceService;

    public PaymentCaptureAndWebhookReconciliationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _paymentService = fixture.GetService<IPaymentService>();
        _invoiceService = fixture.GetService<IInvoiceService>();
    }

    private PaymentService CreateService(
        IPaymentProviderManager providerManager,
        IMerchelloNotificationPublisher? notificationPublisher = null) =>
        new(
            providerManager,
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<PaymentFactory>(),
            _fixture.GetService<ICurrencyService>(),
            notificationPublisher ?? _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IRateLimiter>(),
            _fixture.GetService<IPaymentIdempotencyService>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<PaymentService>.Instance);

    private static (Mock<IPaymentProviderManager> Manager, Mock<IPaymentProvider> Provider) CreateAuthCaptureProviderMock(
        string alias = "stripe")
    {
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = alias,
            DisplayName = "Test Gateway",
            SupportsAuthAndCapture = true,
            SupportsRefunds = true,
            SupportsPartialRefunds = true
        });
        providerMock.Setup(p => p.GetAvailablePaymentMethods()).Returns([]);

        var setting = new PaymentProviderSetting
        {
            ProviderAlias = alias,
            DisplayName = "Test Gateway",
            IsEnabled = true
        };
        var registered = new RegisteredPaymentProvider(providerMock.Object, setting);

        var managerMock = new Mock<IPaymentProviderManager>();
        managerMock
            .Setup(m => m.GetProviderAsync(alias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(registered);

        return (managerMock, providerMock);
    }

    [Fact]
    public async Task AuthorizeThenPartialCapture_UpdatesAmountsStatusAndBlocksPreCaptureRefund()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var (managerMock, providerMock) = CreateAuthCaptureProviderMock("stripe");
        providerMock
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentResult.Authorized("pi_auth_100", 100m));
        providerMock
            .Setup(p => p.CapturePaymentAsync("pi_auth_100", 75m, invoice.CurrencyCode, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentCaptureResult.Successful("pi_auth_100", 75m));

        var service = CreateService(managerMock.Object);

        // Act 1 - Authorize
        var authResult = await service.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            Amount = 100m
        });

        // Assert 1 - Payment is Authorized, not Paid, and cannot be refunded before capture
        authResult.Success.ShouldBeTrue();
        var authPayment = authResult.ResultObject!;
        authPayment.CaptureStatus.ShouldBe(PaymentCaptureStatus.Authorized);
        authPayment.AuthorizedAmount.ShouldBe(100m);
        authPayment.DateCapturedUtc.ShouldBeNull();
        authPayment.GetRefundableAmount().ShouldBe(0m);

        var authStatus = await service.GetInvoicePaymentStatusAsync(invoice.Id);
        authStatus.ShouldBe(InvoicePaymentStatus.Authorized);

        var refundBeforeCapture = await service.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = authPayment.Id,
            Reason = "Should fail"
        });
        refundBeforeCapture.Success.ShouldBeFalse();
        refundBeforeCapture.Messages.ShouldContain(m => m.Message!.Contains("uncaptured authorization", StringComparison.OrdinalIgnoreCase));

        // Act 2 - Partial Capture (75 of 100)
        var captureResult = await service.CapturePaymentAsync(new CapturePaymentParameters
        {
            PaymentId = authPayment.Id,
            Amount = 75m
        });

        // Assert 2 - Payment is Captured with adjusted Amount and preserved AuthorizedAmount
        captureResult.Success.ShouldBeTrue();
        var captured = captureResult.ResultObject!;
        captured.CaptureStatus.ShouldBe(PaymentCaptureStatus.Captured);
        captured.Amount.ShouldBe(75m);
        captured.AuthorizedAmount.ShouldBe(100m);
        captured.DateCapturedUtc.ShouldNotBeNull();
        captured.GetRefundableAmount().ShouldBe(75m);

        var statusAfterPartial = await service.GetInvoicePaymentStatusAsync(invoice.Id);
        statusAfterPartial.ShouldBe(InvoicePaymentStatus.PartiallyPaid);

        // Second capture attempt must fail
        var secondCapture = await service.CapturePaymentAsync(new CapturePaymentParameters
        {
            PaymentId = authPayment.Id
        });
        secondCapture.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task VoidAuthorizationAsync_CallsProviderAndRevertsInvoiceToUnpaid()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 80m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var (managerMock, providerMock) = CreateAuthCaptureProviderMock("stripe");
        providerMock
            .Setup(p => p.VoidPaymentAsync("pi_void_80", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentVoidResult.Successful("pi_void_80"));

        var service = CreateService(managerMock.Object);
        var recorded = await service.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = "pi_void_80",
            Amount = 80m,
            CaptureStatus = PaymentCaptureStatus.Authorized
        });
        recorded.Success.ShouldBeTrue();

        // Act
        var voidResult = await service.VoidAuthorizationAsync(new VoidPaymentParameters
        {
            PaymentId = recorded.ResultObject!.Id,
            Reason = "Customer cancelled order"
        });

        // Assert
        voidResult.Success.ShouldBeTrue();
        voidResult.ResultObject!.CaptureStatus.ShouldBe(PaymentCaptureStatus.Voided);
        voidResult.ResultObject.PaymentSuccess.ShouldBeFalse();
        (await service.GetInvoicePaymentStatusAsync(invoice.Id)).ShouldBe(InvoicePaymentStatus.Unpaid);

        providerMock.Verify(p => p.VoidPaymentAsync("pi_void_80", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RecordWebhookRefundAsync_ReconcilesExternalRefundAndDeduplicatesRepeatedWebhooks()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var recorded = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = "pi_orig_100",
            Amount = 100m
        });
        recorded.Success.ShouldBeTrue();

        // Act 1 - External partial refund via webhook (40)
        var refund1 = await _paymentService.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "stripe",
            RefundTransactionId = "re_ext_40",
            OriginalTransactionId = "pi_orig_100",
            Amount = 40m,
            CurrencyCode = invoice.CurrencyCode,
            WebhookEventId = "evt_ref_1",
            Reason = "requested_by_customer"
        });

        refund1.Success.ShouldBeTrue();
        refund1.ResultObject.ShouldNotBeNull();
        refund1.ResultObject!.Amount.ShouldBe(-40m);
        refund1.ResultObject.ParentPaymentId.ShouldBe(recorded.ResultObject!.Id);
        (await _paymentService.GetInvoicePaymentStatusAsync(invoice.Id)).ShouldBe(InvoicePaymentStatus.PartiallyRefunded);

        // Act 2 - Duplicate webhook delivery with same RefundTransactionId
        var duplicate = await _paymentService.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "stripe",
            RefundTransactionId = "re_ext_40",
            OriginalTransactionId = "pi_orig_100",
            Amount = 40m,
            CurrencyCode = invoice.CurrencyCode,
            WebhookEventId = "evt_ref_1_retry"
        });

        duplicate.Success.ShouldBeTrue();
        var allPayments = (await _paymentService.GetPaymentsForInvoiceAsync(invoice.Id)).ToList();
        allPayments.Count(p => p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund).ShouldBe(1);

        // Act 3 - Cross-provider webhook for a different provider must NOT refund a Stripe payment
        var crossProvider = await _paymentService.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "mollie",
            RefundTransactionId = "re_cross_provider",
            OriginalTransactionId = "pi_orig_100",
            Amount = 100m,
            CurrencyCode = invoice.CurrencyCode,
            WebhookEventId = "mollie_cross_100",
            IsCumulativeAmount = true
        });
        crossProvider.ResultObject.ShouldBeNull();

        // Act 4 - Cumulative refund webhook from the matching provider (e.g. Stripe charge.refunded reporting cumulative 100 after 40 already refunded -> delta 60)
        var cumulative = await _paymentService.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "stripe",
            RefundTransactionId = "ch-ref-evt_cum_100",
            OriginalTransactionId = "pi_orig_100",
            Amount = 100m,
            CurrencyCode = invoice.CurrencyCode,
            WebhookEventId = "stripe_cum_100",
            IsCumulativeAmount = true
        });

        cumulative.Success.ShouldBeTrue();
        cumulative.ResultObject.ShouldNotBeNull();
        cumulative.ResultObject!.Amount.ShouldBe(-60m);
        (await _paymentService.GetInvoicePaymentStatusAsync(invoice.Id)).ShouldBe(InvoicePaymentStatus.Refunded);
    }

    [Fact]
    public async Task RecordPaymentDisputeAsync_UpdatesDisputeFlagsAndHoldHandlerPutsUnshippedOrderOnHold()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var recorded = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = "pi_dispute_1",
            Amount = 100m
        });
        recorded.Success.ShouldBeTrue();

        // Act 1 - Open dispute
        var opened = await _paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            DisputeId = "dp_123",
            OriginalTransactionId = "pi_dispute_1",
            IsResolved = false,
            Amount = 100m,
            Reason = "fraudulent",
            WebhookEventId = "evt_dp_open"
        });

        opened.Success.ShouldBeTrue();
        opened.ResultObject.ShouldNotBeNull();
        opened.ResultObject!.IsDisputed.ShouldBeTrue();
        opened.ResultObject.DisputeStatus.ShouldBe("open");
        opened.ResultObject.DisputeReason.ShouldBe("fraudulent");

        var detailsWhileDisputed = _paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = await _paymentService.GetPaymentsForInvoiceAsync(invoice.Id),
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode
        });
        detailsWhileDisputed.HasActiveDispute.ShouldBeTrue();

        // Verify PaymentDisputeOrderHoldHandler puts unshipped order OnHold
        var holdHandler = new PaymentDisputeOrderHoldHandler(_invoiceService, NullLogger<PaymentDisputeOrderHoldHandler>.Instance);
        await holdHandler.HandleAsync(
            new PaymentDisputeOpenedNotification(opened.ResultObject, "dp_123", "fraudulent", 100m),
            CancellationToken.None);

        var reloadedOrder = await _fixture.DbContext.Orders.AsNoTracking().FirstAsync(o => o.Id == order.Id);
        reloadedOrder.Status.ShouldBe(OrderStatus.OnHold);

        // Act 2 - Resolve dispute
        var resolved = await _paymentService.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "stripe",
            DisputeId = "dp_123",
            OriginalTransactionId = "pi_dispute_1",
            IsResolved = true,
            Outcome = "won",
            WebhookEventId = "evt_dp_closed"
        });

        resolved.Success.ShouldBeTrue();
        resolved.ResultObject!.IsDisputed.ShouldBeFalse();
        resolved.ResultObject.DisputeStatus.ShouldBe("won");
    }

    [Fact]
    public async Task RecordPaymentFailureAsync_CancellationOnAuthorizedPayment_MarksVoided()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 60m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var recorded = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = "pi_cancel_60",
            Amount = 60m,
            CaptureStatus = PaymentCaptureStatus.Authorized
        });
        recorded.Success.ShouldBeTrue();

        // Act
        var cancelResult = await _paymentService.RecordPaymentFailureAsync(new RecordPaymentFailureParameters
        {
            ProviderAlias = "stripe",
            TransactionId = "pi_cancel_60",
            InvoiceId = invoice.Id,
            IsCancelled = true,
            Reason = "abandoned"
        });

        // Assert
        cancelResult.Success.ShouldBeTrue();
        cancelResult.ResultObject!.CaptureStatus.ShouldBe(PaymentCaptureStatus.Voided);
        cancelResult.ResultObject.PaymentSuccess.ShouldBeFalse();
        (await _paymentService.GetInvoicePaymentStatusAsync(invoice.Id)).ShouldBe(InvoicePaymentStatus.Unpaid);
    }

    [Fact]
    public async Task PaymentWebhookController_DispatchesRefundAndDisputeEventsToPaymentService()
    {
        var providerManagerMock = new Mock<IPaymentProviderManager>();
        var paymentServiceMock = new Mock<IPaymentService>();
        var invoiceServiceMock = new Mock<IInvoiceService>();
        var securityServiceMock = new Mock<IWebhookSecurityService>();
        var providerMock = new Mock<IPaymentProvider>();

        providerMock
            .Setup(x => x.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        providerMock
            .Setup(x => x.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(WebhookProcessingResult.Successful(
                eventType: WebhookEventType.DisputeOpened,
                transactionId: "dp_webhook_1",
                amount: 45m,
                eventId: "evt_dp_1",
                currencyCode: "USD",
                originalTransactionId: "pi_orig_45",
                reason: "product_not_received"));

        providerManagerMock
            .Setup(x => x.GetProviderAsync("stripe", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, new PaymentProviderSetting { ProviderAlias = "stripe", IsEnabled = true }));
        securityServiceMock
            .Setup(x => x.TryMarkAsProcessingAsync("stripe", "evt_dp_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        paymentServiceMock
            .Setup(x => x.RecordPaymentDisputeAsync(It.IsAny<RecordPaymentDisputeParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<Payment?> { ResultObject = new Payment { TransactionId = "pi_orig_45" } });

        var controller = new PaymentWebhookController(
            providerManagerMock.Object,
            paymentServiceMock.Object,
            invoiceServiceMock.Object,
            securityServiceMock.Object,
            NullLogger<PaymentWebhookController>.Instance);

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
        var bytes = Encoding.UTF8.GetBytes("""{"id":"evt_dp_1"}""");
        httpContext.Request.Body = new MemoryStream(bytes);
        httpContext.Request.ContentLength = bytes.Length;
        httpContext.Request.ContentType = "application/json";
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var response = await controller.HandleWebhook("stripe");

        response.ShouldBeOfType<OkObjectResult>();
        paymentServiceMock.Verify(
            x => x.RecordPaymentDisputeAsync(
                It.Is<RecordPaymentDisputeParameters>(p =>
                    p.DisputeId == "dp_webhook_1" &&
                    p.OriginalTransactionId == "pi_orig_45" &&
                    !p.IsResolved &&
                    p.Reason == "product_not_received"),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task NetsEasy_AuthorizeCaptureThenChargeCreatedWebhook_DoesNotInsertDuplicatePayment()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var (managerMock, providerMock) = CreateAuthCaptureProviderMock("nets-easy");
        providerMock
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentResult.Authorized("nets_pay_100", 100m));
        providerMock
            .Setup(p => p.CapturePaymentAsync("nets_pay_100", 100m, invoice.CurrencyCode, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentCaptureResult.Successful("nets_pay_100", 100m, replacePaymentTransactionId: false));
        providerMock
            .Setup(p => p.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        providerMock
            .Setup(p => p.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(WebhookProcessingResult.Successful(
                eventType: WebhookEventType.PaymentCompleted,
                transactionId: "nets_pay_100",
                invoiceId: invoice.Id,
                amount: 100m,
                eventId: "evt_nets_chg_1",
                currencyCode: invoice.CurrencyCode,
                isAuthorizedOnly: false));

        var service = CreateService(managerMock.Object);

        // 1. Authorize -> 2. Manual capture (retains nets_pay_100)
        var auth = await service.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "nets-easy",
            Amount = 100m
        });
        auth.Success.ShouldBeTrue();

        var cap = await service.CapturePaymentAsync(new CapturePaymentParameters
        {
            PaymentId = auth.ResultObject!.Id,
            Amount = 100m
        });
        cap.Success.ShouldBeTrue();
        cap.ResultObject!.TransactionId.ShouldBe("nets_pay_100");

        // 3. Subsequent payment.charge.created.v2 webhook arrives with TransactionId = nets_pay_100
        var securityMock = new Mock<IWebhookSecurityService>();
        securityMock.Setup(s => s.TryMarkAsProcessingAsync("nets-easy", "evt_nets_chg_1", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var controller = new PaymentWebhookController(
            managerMock.Object,
            service,
            _invoiceService,
            securityMock.Object,
            NullLogger<PaymentWebhookController>.Instance);

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
        var bytes = Encoding.UTF8.GetBytes("""{"id":"evt_nets_chg_1"}""");
        httpContext.Request.Body = new MemoryStream(bytes);
        httpContext.Request.ContentLength = bytes.Length;
        httpContext.Request.ContentType = "application/json";
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var response = await controller.HandleWebhook("nets-easy");
        response.ShouldBeOfType<OkObjectResult>();

        var payments = (await service.GetPaymentsForInvoiceAsync(invoice.Id)).ToList();
        payments.Count.ShouldBe(1);
        payments[0].TransactionId.ShouldBe("nets_pay_100");
        payments[0].CaptureStatus.ShouldBe(PaymentCaptureStatus.Captured);
    }

    [Fact]
    public async Task WorldPay_CheckoutLinkDataThenSentForSettlementWebhookWithPaymentId_ReconcilesWithoutDuplicateRow()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 75m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var recorded = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "worldpay",
            TransactionId = "link_data_tok_xyz",
            Amount = 75m,
            CaptureStatus = PaymentCaptureStatus.Authorized
        });
        recorded.Success.ShouldBeTrue();

        var (managerMock, providerMock) = CreateAuthCaptureProviderMock("worldpay");
        providerMock
            .Setup(p => p.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        providerMock
            .Setup(p => p.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(WebhookProcessingResult.Successful(
                eventType: WebhookEventType.PaymentCompleted,
                transactionId: "wp_payment_id_999",
                invoiceId: invoice.Id,
                amount: 75m,
                eventId: "evt_wp_settled_1",
                currencyCode: invoice.CurrencyCode,
                isAuthorizedOnly: false));

        var securityMock = new Mock<IWebhookSecurityService>();
        securityMock.Setup(s => s.TryMarkAsProcessingAsync("worldpay", "evt_wp_settled_1", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var controller = new PaymentWebhookController(
            managerMock.Object,
            _paymentService,
            _invoiceService,
            securityMock.Object,
            NullLogger<PaymentWebhookController>.Instance);

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
        var bytes = Encoding.UTF8.GetBytes("""{"eventId":"evt_wp_settled_1"}""");
        httpContext.Request.Body = new MemoryStream(bytes);
        httpContext.Request.ContentLength = bytes.Length;
        httpContext.Request.ContentType = "application/json";
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var response = await controller.HandleWebhook("worldpay");
        response.ShouldBeOfType<OkObjectResult>();

        var payments = (await _paymentService.GetPaymentsForInvoiceAsync(invoice.Id)).ToList();
        payments.Count.ShouldBe(1);
        payments[0].TransactionId.ShouldBe("link_data_tok_xyz");
        payments[0].CaptureStatus.ShouldBe(PaymentCaptureStatus.Captured);
    }

    [Fact]
    public async Task CaptureWebhookWithOriginalTransactionId_AndBuckarooCancelAuthorize_TransitionExistingAuthorizedPayment()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice1 = dataBuilder.CreateInvoice(total: 90m);
        var invoice2 = dataBuilder.CreateInvoice(total: 45m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // 1. PayPal / Buckaroo capture webhook with OriginalTransactionId transitions Authorized -> Captured without duplicating
        var auth1 = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice1.Id,
            ProviderAlias = "paypal",
            TransactionId = "AUTH-PP-1",
            Amount = 90m,
            CaptureStatus = PaymentCaptureStatus.Authorized
        });
        auth1.Success.ShouldBeTrue();

        var capRecord = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice1.Id,
            ProviderAlias = "paypal",
            TransactionId = "CAP-PP-1",
            OriginalTransactionId = "AUTH-PP-1",
            Amount = 90m,
            CaptureStatus = PaymentCaptureStatus.Captured
        });
        capRecord.Success.ShouldBeTrue();

        var inv1Payments = (await _paymentService.GetPaymentsForInvoiceAsync(invoice1.Id)).ToList();
        inv1Payments.Count.ShouldBe(1);
        inv1Payments[0].TransactionId.ShouldBe("CAP-PP-1");
        inv1Payments[0].CaptureStatus.ShouldBe(PaymentCaptureStatus.Captured);

        // 2. Buckaroo CancelAuthorize webhook carries TransactionId = BRQ-VOID-1 and OriginalTransactionId = BRQ-AUTH-2
        var auth2 = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice2.Id,
            ProviderAlias = "buckaroo",
            TransactionId = "BRQ-AUTH-2",
            Amount = 45m,
            CaptureStatus = PaymentCaptureStatus.Authorized
        });
        auth2.Success.ShouldBeTrue();

        var (managerMock, providerMock) = CreateAuthCaptureProviderMock("buckaroo");
        providerMock
            .Setup(p => p.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        providerMock
            .Setup(p => p.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(WebhookProcessingResult.Successful(
                eventType: WebhookEventType.PaymentCancelled,
                transactionId: "BRQ-VOID-1",
                invoiceId: invoice2.Id,
                amount: 45m,
                eventId: "evt_brq_cancel_1",
                currencyCode: invoice2.CurrencyCode,
                originalTransactionId: "BRQ-AUTH-2"));

        var securityMock = new Mock<IWebhookSecurityService>();
        securityMock.Setup(s => s.TryMarkAsProcessingAsync("buckaroo", "evt_brq_cancel_1", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var controller = new PaymentWebhookController(
            managerMock.Object,
            _paymentService,
            _invoiceService,
            securityMock.Object,
            NullLogger<PaymentWebhookController>.Instance);

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
        var bytes = Encoding.UTF8.GetBytes("""{"event":"cancel"}""");
        httpContext.Request.Body = new MemoryStream(bytes);
        httpContext.Request.ContentLength = bytes.Length;
        httpContext.Request.ContentType = "application/json";
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var cancelResponse = await controller.HandleWebhook("buckaroo");
        cancelResponse.ShouldBeOfType<OkObjectResult>();

        var inv2Payments = (await _paymentService.GetPaymentsForInvoiceAsync(invoice2.Id)).ToList();
        inv2Payments.Count.ShouldBe(1);
        inv2Payments[0].CaptureStatus.ShouldBe(PaymentCaptureStatus.Voided);
        inv2Payments[0].PaymentSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task RecordWebhookRefundAsync_WithNullOrZeroAmountWithoutExplicitIsFullRefund_DoesNotFabricateFullRefund()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var recorded = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "shoppay",
            TransactionId = "sp_paid_100",
            Amount = 100m
        });
        recorded.Success.ShouldBeTrue();

        var nullAmountRefund = await _paymentService.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "shoppay",
            RefundTransactionId = "sp_ref_null",
            OriginalTransactionId = "sp_paid_100",
            Amount = null,
            IsFullRefund = false,
            CurrencyCode = invoice.CurrencyCode,
            WebhookEventId = "evt_sp_ref_null"
        });

        nullAmountRefund.ResultObject.ShouldBeNull();
        (await _paymentService.GetInvoicePaymentStatusAsync(invoice.Id)).ShouldBe(InvoicePaymentStatus.Paid);

        var explicitFullRefund = await _paymentService.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "shoppay",
            RefundTransactionId = "sp_ref_full",
            OriginalTransactionId = "sp_paid_100",
            Amount = null,
            IsFullRefund = true,
            CurrencyCode = invoice.CurrencyCode,
            WebhookEventId = "evt_sp_ref_full"
        });

        explicitFullRefund.Success.ShouldBeTrue();
        explicitFullRefund.ResultObject.ShouldNotBeNull();
        explicitFullRefund.ResultObject!.Amount.ShouldBe(-100m);
        (await _paymentService.GetInvoicePaymentStatusAsync(invoice.Id)).ShouldBe(InvoicePaymentStatus.Refunded);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_OrderLinesIncludeShippingTaxAndNeverEmitZeroRateWithPositiveTax()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 10m);
        var invoice = dataBuilder.CreateInvoice(total: 132m);
        invoice.SubTotal = 100m;
        invoice.Discount = 0m;
        invoice.Tax = 22m; // £20 item VAT + £2 shipping VAT (20% on £10 shipping)
        invoice.Total = 132m;
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        order.ShippingCost = 10m;
        dataBuilder.CreateLineItem(order, name: "Widget", quantity: 1, amount: 100m, isTaxable: true, taxRate: 20m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        PaymentRequest? capturedRequest = null;
        var (managerMock, providerMock) = CreateAuthCaptureProviderMock("klarna");
        providerMock
            .Setup(p => p.CreatePaymentSessionAsync(It.IsAny<PaymentRequest>(), It.IsAny<CancellationToken>()))
            .Callback<PaymentRequest, CancellationToken>((req, _) => capturedRequest = req)
            .ReturnsAsync(PaymentSessionResult.Redirect("https://klarna.test/hpp", "sess_1"));

        var service = CreateService(managerMock.Object);
        var session = await service.CreatePaymentSessionAsync(new CreatePaymentSessionParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "klarna",
            MethodAlias = "klarna-pay-later",
            ReturnUrl = "https://shop.test/return",
            CancelUrl = "https://shop.test/cancel"
        });

        session.Success.ShouldBeTrue();
        capturedRequest.ShouldNotBeNull();
        capturedRequest!.OrderLines.ShouldNotBeNull();
        capturedRequest.OrderLines!.Sum(l => l.TotalAmount).ShouldBe(132m);

        var shippingLine = capturedRequest.OrderLines.Single(l => l.Type == "shipping_fee");
        shippingLine.TotalAmount.ShouldBe(12m);
        shippingLine.TaxAmount.ShouldBe(2m);
        shippingLine.TaxRate.ShouldBe(20m);

        // Invariant: NEVER emit a line with TaxRate == 0 and TaxAmount > 0
        capturedRequest.OrderLines.ShouldNotContain(l => l.TaxRate == 0m && l.TaxAmount > 0m);
    }
}
