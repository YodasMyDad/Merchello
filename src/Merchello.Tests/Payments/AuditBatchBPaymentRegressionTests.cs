using System.Net;
using System.Text;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Authorization.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Payments;

[Collection("Integration Tests")]
public class AuditBatchBPaymentRegressionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IPaymentService _paymentService;
    private readonly IInvoiceService _invoiceService;
    private readonly IGiftCardService _giftCardService;
    private readonly IInventoryService _inventoryService;
    private readonly IUnpaidInvoiceExpirationService _expirationService;
    private readonly ICheckoutService _checkoutService;
    private readonly ICheckoutSessionService _checkoutSessionService;

    public AuditBatchBPaymentRegressionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();

        _paymentService = fixture.GetService<IPaymentService>();
        _invoiceService = fixture.GetService<IInvoiceService>();
        _giftCardService = fixture.GetService<IGiftCardService>();
        _inventoryService = fixture.GetService<IInventoryService>();
        _expirationService = fixture.GetService<IUnpaidInvoiceExpirationService>();
        _checkoutService = fixture.GetService<ICheckoutService>();
        _checkoutSessionService = fixture.GetService<ICheckoutSessionService>();
    }

    #region ASYNC-02 — Request-abort token stays live after charge

    [Fact]
    public async Task ASYNC02_ProcessPaymentAsync_CancelledCallerTokenAfterProviderCharge_StillCommitsAndPublishes()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        using var cts = new CancellationTokenSource();
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "disconnect-pay",
            DisplayName = "Disconnect Pay"
        });
        providerMock.Setup(x => x.GetAvailablePaymentMethods()).Returns([]);
        providerMock
            .Setup(x => x.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                // Simulate client disconnecting the instant the gateway approves the charge
                cts.Cancel();
                return PaymentResult.Completed($"txn-disc-{Guid.NewGuid():N}", 100m);
            });

        var pmMock = CreateProviderManagerMock("disconnect-pay", providerMock.Object);
        var notificationTokens = new List<CancellationToken>();
        var notificationPublisherMock = new Mock<IMerchelloNotificationPublisher>();
        notificationPublisherMock
            .Setup(p => p.PublishCancelableAsync(It.IsAny<PaymentCreatingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        notificationPublisherMock
            .Setup(p => p.PublishAsync(It.IsAny<PaymentCreatedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<PaymentCreatedNotification, CancellationToken>((_, ct) => notificationTokens.Add(ct))
            .Returns(Task.CompletedTask);

        var service = CreatePaymentService(pmMock.Object, notificationPublisher: notificationPublisherMock.Object);

        var result = await service.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "disconnect-pay",
            Amount = 100m,
            IdempotencyKey = $"idem-disc-{Guid.NewGuid():N}"
        }, cts.Token);

        result.Success.ShouldBeTrue();
        result.ResultObject.ShouldNotBeNull();
        result.ResultObject.PaymentSuccess.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var persisted = await _fixture.DbContext.Payments
            .AsNoTracking()
            .Where(p => p.InvoiceId == invoice.Id)
            .ToListAsync();
        persisted.Count.ShouldBe(1);
        persisted[0].Amount.ShouldBe(100m);
        persisted[0].PaymentSuccess.ShouldBeTrue();

        notificationTokens.Count.ShouldBe(1);
        notificationTokens[0].IsCancellationRequested.ShouldBeFalse();
    }

    [Fact]
    public async Task ASYNC02_MerchelloNotificationPublisher_PublishAsync_RunsAllHandlersWhenCallerTokenCancelled()
    {
        var executed = new List<(string Name, bool TokenCancelled)>();
        var services = new ServiceCollection();
        services.AddTransient<INotificationAsyncHandler<PaymentCreatedNotification>>(_ =>
            new RecordingPaymentCreatedHandler("first", executed));
        services.AddTransient<INotificationAsyncHandler<PaymentCreatedNotification>>(_ =>
            new SecondRecordingPaymentCreatedHandler("second", executed));

        using var provider = services.BuildServiceProvider();
        var publisher = new MerchelloNotificationPublisher(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MerchelloNotificationPublisher>.Instance);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await publisher.PublishAsync(
            new PaymentCreatedNotification(new Payment { Id = Guid.NewGuid(), InvoiceId = Guid.NewGuid() }),
            cts.Token);

        executed.Count.ShouldBe(2);
        executed[0].Name.ShouldBe("first");
        executed[0].TokenCancelled.ShouldBeFalse();
        executed[1].Name.ShouldBe("second");
        executed[1].TokenCancelled.ShouldBeFalse();
    }

    [Fact]
    public async Task ASYNC02_RecordPaymentAsync_PostCommitNotificationFailure_StillReturnsSuccess()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 50m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var publisherMock = new Mock<IMerchelloNotificationPublisher>();
        publisherMock
            .Setup(p => p.PublishCancelableAsync(It.IsAny<PaymentCreatingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        publisherMock
            .Setup(p => p.PublishAsync(It.IsAny<PaymentCreatedNotification>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated downstream email outage"));

        var service = CreatePaymentService(
            _fixture.PaymentProviderManagerMock.Object,
            notificationPublisher: publisherMock.Object);

        var result = await service.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = $"tx-notify-fail-{Guid.NewGuid():N}",
            Amount = 50m
        });

        result.Success.ShouldBeTrue();
        result.ResultObject.ShouldNotBeNull();

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Payments.CountAsync(p => p.InvoiceId == invoice.Id)).ShouldBe(1);
    }

    [Fact]
    public async Task ASYNC02_ProcessRefundAsync_CancelledCallerTokenAfterProviderRefund_StillPersistsRefund()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var original = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "disconnect-refund",
            TransactionId = $"tx-ref-orig-{Guid.NewGuid():N}",
            Amount = 100m
        });
        original.Success.ShouldBeTrue();

        using var cts = new CancellationTokenSource();
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "disconnect-refund",
            DisplayName = "Disconnect Refund",
            SupportsRefunds = true,
            SupportsPartialRefunds = true
        });
        providerMock.Setup(x => x.GetAvailablePaymentMethods()).Returns([]);
        providerMock
            .Setup(x => x.RefundPaymentAsync(It.IsAny<RefundRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                cts.Cancel();
                return RefundResult.Successful($"re-disc-{Guid.NewGuid():N}", 40m);
            });

        var pmMock = CreateProviderManagerMock("disconnect-refund", providerMock.Object);
        var service = CreatePaymentService(pmMock.Object);

        var refundResult = await service.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = original.ResultObject!.Id,
            Amount = 40m,
            Reason = "Partial refund disconnect test",
            IdempotencyKey = $"idem-ref-disc-{Guid.NewGuid():N}"
        }, cts.Token);

        refundResult.Success.ShouldBeTrue();
        refundResult.ResultObject.ShouldNotBeNull();

        _fixture.DbContext.ChangeTracker.Clear();
        var refunds = await _fixture.DbContext.Payments
            .AsNoTracking()
            .Where(p => p.ParentPaymentId == original.ResultObject.Id)
            .ToListAsync();
        refunds.Count.ShouldBe(1);
        Math.Abs(refunds[0].Amount).ShouldBe(40m);
    }

    [Fact]
    public async Task ASYNC02_PublishDeferredInvoiceNotificationsAsync_WhenPublishFails_RollsBackClaimWithNoneToken()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 75m);
        invoice.ExtendedData["KeepKey"] = "KeepValue";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var attempts = 0;
        var publisherMock = new Mock<IMerchelloNotificationPublisher>();
        publisherMock
            .Setup(p => p.PublishAsync(It.IsAny<InvoiceSavedNotification>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                attempts++;
                if (attempts == 1)
                {
                    throw new InvalidOperationException("Transient notification error");
                }

                return Task.CompletedTask;
            });

        var invoiceService = CreateInvoiceService(publisherMock.Object);

        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();

        // First call throws during publish with a cancelled caller token -> must roll back claim cleanly
        await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, cancelledCts.Token);

        _fixture.DbContext.ChangeTracker.Clear();
        var afterFirst = await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        afterFirst.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.NotificationsPublished).ShouldBeFalse();
        afterFirst.ExtendedData["KeepKey"].UnwrapJsonElement().ShouldNotBeNull().ToString().ShouldBe("KeepValue");

        // Second call (retry) must succeed and persist NotificationsPublished = true
        await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, CancellationToken.None);

        _fixture.DbContext.ChangeTracker.Clear();
        var afterSecond = await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        afterSecond.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.NotificationsPublished).ShouldBeTrue();
        afterSecond.ExtendedData["KeepKey"].UnwrapJsonElement().ShouldNotBeNull().ToString().ShouldBe("KeepValue");
        attempts.ShouldBe(2);
    }

    [Fact]
    public async Task ASYNC02_WebhookAlreadyExists_StillInvokesIdempotentDeferredNotifications()
    {
        var invoiceId = Guid.NewGuid();
        var providerMock = new Mock<IPaymentProvider>();
        providerMock
            .Setup(x => x.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        providerMock
            .Setup(x => x.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebhookProcessingResult
            {
                Success = true,
                EventType = WebhookEventType.PaymentCompleted,
                EventId = "evt_already_exists",
                TransactionId = "pi_already_exists",
                InvoiceId = invoiceId,
                Amount = 50m,
                CurrencyCode = "USD"
            });

        var pmMock = CreateProviderManagerMock("stripe", providerMock.Object);
        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(x => x.GetPaymentByTransactionIdAsync("pi_already_exists", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Payment
            {
                Id = Guid.NewGuid(),
                InvoiceId = invoiceId,
                TransactionId = "pi_already_exists",
                PaymentSuccess = true,
                CaptureStatus = PaymentCaptureStatus.Captured
            });

        var invoiceServiceMock = new Mock<IInvoiceService>();
        var securityServiceMock = new Mock<IWebhookSecurityService>();
        securityServiceMock.Setup(x => x.IsRateLimited("stripe", It.IsAny<string?>())).Returns(false);
        securityServiceMock
            .Setup(x => x.TryMarkAsProcessingAsync("stripe", "evt_already_exists", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var controller = new PaymentWebhookController(
            pmMock.Object,
            paymentServiceMock.Object,
            invoiceServiceMock.Object,
            securityServiceMock.Object,
            NullLogger<PaymentWebhookController>.Instance);

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.20");
        httpContext.Request.Method = HttpMethods.Post;
        httpContext.Request.ContentType = "application/json";
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"id\":\"evt_already_exists\"}"));
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var response = await controller.HandleWebhook("stripe", CancellationToken.None);

        response.ShouldBeOfType<OkObjectResult>();
        invoiceServiceMock.Verify(
            x => x.PublishDeferredInvoiceNotificationsAsync(invoiceId, CancellationToken.None),
            Times.Once);
    }

    #endregion

    #region ASYNC-03 — Pending async payments & late settlement reinstatement

    [Fact]
    public async Task ASYNC03_PendingAsyncPayment_StampsInvoiceAndSkipsExpirationUntilPendingTtlExpires()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Async WH", "US");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var taxGroup = dataBuilder.CreateTaxGroup("Zero", 0m);
        var productRoot = dataBuilder.CreateProductRoot("SEPA Item", taxGroup);
        var product = dataBuilder.CreateProduct("SEPA Variant", productRoot, price: 100m);
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 5, trackStock: true);
        var customer = dataBuilder.CreateCustomer("sepa@example.com", "Sepa", "Buyer");

        var invoice = dataBuilder.CreateInvoice(customerEmail: customer.Email, total: 100m, customer: customer);
        invoice.BasketId = Guid.NewGuid();
        invoice.DateCreated = DateTime.UtcNow.AddHours(-48);
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        dataBuilder.CreateLineItem(order, product, quantity: 1, amount: 100m);
        await dataBuilder.SaveChangesAsync();
        await _inventoryService.ReserveStockAsync(product.Id, warehouse.Id, 1);
        _fixture.DbContext.ChangeTracker.Clear();

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe-sepa",
            DisplayName = "Stripe SEPA"
        });
        providerMock.Setup(x => x.GetAvailablePaymentMethods()).Returns([]);
        providerMock
            .Setup(x => x.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentResult.Pending("pi_sepa_pending_1", 100m));

        var pmMock = CreateProviderManagerMock("stripe-sepa", providerMock.Object);
        var service = CreatePaymentService(pmMock.Object);

        var pendingResult = await service.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe-sepa",
            Amount = 100m
        });
        pendingResult.Success.ShouldBeTrue();
        pendingResult.ResultObject.ShouldNotBeNull().PaymentResult.ShouldNotBeNull().Status.ShouldBe(PaymentResultStatus.Pending);

        _fixture.DbContext.ChangeTracker.Clear();
        var stamped = await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        stamped.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc).ShouldBeTrue();
        stamped.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentProviderAlias].UnwrapJsonElement().ShouldNotBeNull().ToString().ShouldBe("stripe-sepa");
        stamped.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentTransactionId].UnwrapJsonElement().ShouldNotBeNull().ToString().ShouldBe("pi_sepa_pending_1");

        // Expiry job with 24h cutoff MUST skip the pending async invoice (within 14-day pending TTL)
        var expiredWithinTtl = await _expirationService.ExpireUnpaidCheckoutInvoicesAsync(TimeSpan.FromHours(24));
        expiredWithinTtl.ShouldBe(0);

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).IsCancelled.ShouldBeFalse();

        // Backdate PendingPaymentInitiatedUtc past 14-day pending TTL -> expiry job NOW cancels it and marks CancelledByExpirationJob
        var tracked = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == invoice.Id);
        tracked.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc] = DateTime.UtcNow.AddDays(-15).ToString("O");
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var expiredAfterTtl = await _expirationService.ExpireUnpaidCheckoutInvoicesAsync(TimeSpan.FromHours(24));
        expiredAfterTtl.ShouldBe(1);

        _fixture.DbContext.ChangeTracker.Clear();
        var cancelled = await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        cancelled.IsCancelled.ShouldBeTrue();
        cancelled.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.CancelledByExpirationJob).ShouldBeTrue();
    }

    [Fact]
    public async Task ASYNC03_LateSettlementWebhook_ReinstatesSystemExpiredInvoice_AndRejectsManuallyCancelledInvoice()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Late WH", "US");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var customer = dataBuilder.CreateCustomer("late@example.com", "Late", "Payer");

        var systemExpired = dataBuilder.CreateInvoice(customerEmail: customer.Email, total: 90m, customer: customer);
        systemExpired.BasketId = Guid.NewGuid();
        systemExpired.DateCreated = DateTime.UtcNow.AddHours(-48);
        dataBuilder.CreateOrder(systemExpired, warehouse, shippingOption, OrderStatus.Pending);

        var manuallyCancelled = dataBuilder.CreateInvoice(customerEmail: customer.Email, total: 90m, customer: customer);
        manuallyCancelled.IsCancelled = true;
        manuallyCancelled.DateCancelled = DateTime.UtcNow.AddHours(-1);
        manuallyCancelled.CancelledBy = "staff@example.com";
        manuallyCancelled.CancellationReason = "Customer requested cancellation";
        dataBuilder.CreateOrder(manuallyCancelled, warehouse, shippingOption, OrderStatus.Cancelled);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Expire systemExpired through the real expiration service
        (await _expirationService.ExpireUnpaidCheckoutInvoicesAsync(TimeSpan.FromHours(24))).ShouldBe(1);
        _fixture.DbContext.ChangeTracker.Clear();

        // A payment typed in by staff is not gateway money, so it is still refused on a system-expired invoice
        var manualAttempt = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = systemExpired.Id,
            ProviderAlias = Constants.PaymentProviders.Aliases.Manual,
            TransactionId = $"manual_late_blocked_{Guid.NewGuid():N}",
            Amount = 90m
        });
        manualAttempt.Success.ShouldBeFalse();

        // Money a gateway took reinstates the system-expired invoice
        var lateWebhook = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = systemExpired.Id,
            ProviderAlias = "stripe",
            TransactionId = $"pi_late_settled_{Guid.NewGuid():N}",
            Amount = 90m,
            AllowRecordOnExpiredInvoice = true
        });
        lateWebhook.Success.ShouldBeTrue();
        lateWebhook.ResultObject.ShouldNotBeNull();

        _fixture.DbContext.ChangeTracker.Clear();
        var reinstated = await _fixture.DbContext.Invoices
            .AsNoTracking()
            .Include(i => i.Orders)
            .SingleAsync(i => i.Id == systemExpired.Id);
        reinstated.IsCancelled.ShouldBeFalse();
        reinstated.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.LatePaymentAfterExpiration).ShouldBeTrue();
        reinstated.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.CancelledByExpirationJob).ShouldBeFalse();
        reinstated.Orders!.Single().Status.ShouldBe(OrderStatus.OnHold);

        // Money a gateway confirmed for an invoice staff cancelled is kept, but the invoice stays cancelled
        var manualCancelAttempt = await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = manuallyCancelled.Id,
            ProviderAlias = "stripe",
            TransactionId = $"pi_manual_cancel_{Guid.NewGuid():N}",
            Amount = 90m,
            AllowRecordOnExpiredInvoice = true
        });
        manualCancelAttempt.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        var stillCancelled = await _fixture.DbContext.Invoices
            .AsNoTracking()
            .Include(i => i.Orders)
            .Include(i => i.Payments)
            .SingleAsync(i => i.Id == manuallyCancelled.Id);
        stillCancelled.IsCancelled.ShouldBeTrue();
        stillCancelled.Orders!.Single().Status.ShouldBe(OrderStatus.Cancelled);
        stillCancelled.Payments!.Single().Amount.ShouldBe(90m);
    }

    #endregion

    #region BUG-04 — Declined split-tender payment leaves invoice Unpaid (not Refunded)

    [Fact]
    public async Task BUG04_DeclinedSplitTenderPayment_RestoresGiftCardAndKeepsInvoiceUnpaidForRetryAndExpiry()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Split WH", "US");
        var shippingOption = dataBuilder.CreateShippingOption("Ground", warehouse, fixedCost: 0m);
        var taxGroup = dataBuilder.CreateTaxGroup("Zero", 0m);
        var productRoot = dataBuilder.CreateProductRoot("Last Unit Item", taxGroup);
        var product = dataBuilder.CreateProduct("Last Unit Variant", productRoot, price: 100m);
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 1, trackStock: true);
        var customer = dataBuilder.CreateCustomer("split@example.com", "Split", "Buyer");

        var basket = _checkoutService.CreateBasket("USD");
        var basketItem = _checkoutService.CreateLineItem(product, 1);
        await _checkoutService.AddToBasketAsync(basket, basketItem, "US");
        basket.DateUpdated = DateTime.UtcNow.AddMinutes(-5);
        _fixture.DbContext.Baskets.Add(basket);

        var invoice = dataBuilder.CreateInvoice(customerEmail: customer.Email, total: 100m, customer: customer);
        invoice.BasketId = basket.Id;
        invoice.SubTotal = 100m;
        invoice.Tax = 0m;
        invoice.BillingAddress = dataBuilder.CreateTestAddress(email: customer.Email, countryCode: "US");
        invoice.ShippingAddress = dataBuilder.CreateTestAddress(email: customer.Email, countryCode: "US");
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        invoice.DateCreated = DateTime.UtcNow;
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        dataBuilder.CreateLineItem(order, product, quantity: 1, amount: 100m);

        await dataBuilder.SaveChangesAsync();
        await _inventoryService.ReserveStockAsync(product.Id, warehouse.Id, 1);
        _fixture.DbContext.ChangeTracker.Clear();

        var giftCardCreate = await _giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 20m,
            CurrencyCode = "USD",
            ActivateImmediately = true
        });
        giftCardCreate.Success.ShouldBeTrue();
        var giftCard = giftCardCreate.ResultObject!;

        var session = new CheckoutSession
        {
            BasketId = basket.Id,
            AppliedGiftCards =
            [
                new AppliedGiftCardSessionItem
                {
                    GiftCardId = giftCard.Id,
                    Code = giftCard.Code,
                    MaskedCode = "****1234",
                    CurrencyCode = "USD",
                    AppliedAmount = 20m,
                    AvailableBalance = 20m
                }
            ]
        };

        // 1. Redeem gift card onto invoice
        var redeemedTracker = new List<CheckoutGiftCardHelper.RedeemedGiftCardEntry>();
        var loadedInvoice = (await _invoiceService.GetInvoiceAsync(invoice.Id))!;
        var gcOutcome = await CheckoutGiftCardHelper.RedeemSessionGiftCardsForInvoiceAsync(
            _giftCardService,
            _paymentService,
            loadedInvoice,
            session,
            redeemedTracker,
            authenticatedCustomerId: null,
            CancellationToken.None);
        gcOutcome.Success.ShouldBeTrue();
        gcOutcome.RemainingBalanceDue.ShouldBe(80m);

        // 2. Primary card declined -> compensate redeemed gift cards
        await CheckoutGiftCardHelper.CompensateRedeemedGiftCardsAsync(
            _giftCardService,
            _paymentService,
            NullLogger.Instance,
            invoice.Id,
            redeemedTracker,
            CancellationToken.None);

        _fixture.DbContext.ChangeTracker.Clear();

        // Gift card balance fully restored
        var reloadedCard = (await _giftCardService.GetGiftCardAsync(giftCard.Id))!;
        reloadedCard.CurrentBalance.ShouldBe(20m);
        reloadedCard.Status.ShouldBe(GiftCardStatus.Active);

        // Invoice status MUST be Unpaid (NOT Refunded), with voided GC row and zero Refund rows
        var status = await _paymentService.GetInvoicePaymentStatusAsync(invoice.Id);
        status.ShouldBe(InvoicePaymentStatus.Unpaid);

        var payments = (await _paymentService.GetPaymentsForInvoiceAsync(invoice.Id)).ToList();
        payments.Count.ShouldBe(1);
        payments[0].PaymentType.ShouldBe(PaymentType.Payment);
        payments[0].PaymentSuccess.ShouldBeFalse();
        payments[0].CaptureStatus.ShouldBe(PaymentCaptureStatus.Voided);

        // Guard allows retry on same invoice
        var guard = CreateGuardService();
        var reloadedInvoice = (await _invoiceService.GetInvoiceAsync(invoice.Id))!;
        guard.ValidateInvoicePayable(reloadedInvoice).ShouldBeNull();

        // GetUnpaidInvoiceForBasketAsync finds and reuses the same invoice
        var reusable = await _invoiceService.GetUnpaidInvoiceForBasketAsync(basket.Id);
        reusable.ShouldNotBeNull();
        reusable.Id.ShouldBe(invoice.Id);

        // If subsequently abandoned, expiration job cancels it and releases the last unit of stock
        var tracked = await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == invoice.Id);
        tracked.DateCreated = DateTime.UtcNow.AddHours(-36);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        (await _expirationService.ExpireUnpaidCheckoutInvoicesAsync(TimeSpan.FromHours(24))).ShouldBe(1);

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).IsCancelled.ShouldBeTrue();
        var pw = await _fixture.DbContext.ProductWarehouses.AsNoTracking()
            .SingleAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
        pw.ReservedStock.ShouldBe(0);
    }

    #endregion

    #region BUG-05 — Abandoned redirect/3DS split-tender gift card sweep

    [Fact]
    public async Task BUG05_AbandonedSplitTenderGiftCardInvoice_ExpirationRestoresGiftCardCancelsInvoiceAndReleasesStock()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Redirect WH", "US");
        var shippingOption = dataBuilder.CreateShippingOption("Ground", warehouse, fixedCost: 0m);
        var taxGroup = dataBuilder.CreateTaxGroup("Zero", 0m);
        var productRoot = dataBuilder.CreateProductRoot("Redirect Item", taxGroup);
        var product = dataBuilder.CreateProduct("Redirect Variant", productRoot, price: 60m);
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 5, trackStock: true);
        var customer = dataBuilder.CreateCustomer("redirect@example.com", "Redirect", "Buyer");

        // Abandoned split-tender invoice ($120 total, $50 gift card redeemed at redirect initiation, shopper closed tab)
        var abandoned = dataBuilder.CreateInvoice(customerEmail: customer.Email, total: 120m, customer: customer);
        abandoned.BasketId = Guid.NewGuid();
        abandoned.CurrencyCode = "USD";
        abandoned.StoreCurrencyCode = "USD";
        abandoned.DateCreated = DateTime.UtcNow.AddHours(-36);
        var abandonedOrder = dataBuilder.CreateOrder(abandoned, warehouse, shippingOption, OrderStatus.Pending);
        dataBuilder.CreateLineItem(abandonedOrder, product, quantity: 2, amount: 60m);

        // Fully gift-card-paid invoice ($50 total, $50 gift card) MUST NOT be expired even without NotificationsPublished
        var fullyPaidByGc = dataBuilder.CreateInvoice(customerEmail: customer.Email, total: 50m, customer: customer);
        fullyPaidByGc.BasketId = Guid.NewGuid();
        fullyPaidByGc.CurrencyCode = "USD";
        fullyPaidByGc.StoreCurrencyCode = "USD";
        fullyPaidByGc.DateCreated = DateTime.UtcNow.AddHours(-36);
        var gcPaidOrder = dataBuilder.CreateOrder(fullyPaidByGc, warehouse, shippingOption, OrderStatus.Pending);
        dataBuilder.CreateLineItem(gcPaidOrder, product, quantity: 1, amount: 50m);

        await dataBuilder.SaveChangesAsync();
        await _inventoryService.ReserveStockAsync(product.Id, warehouse.Id, 3);
        _fixture.DbContext.ChangeTracker.Clear();

        var card1 = (await _giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 50m,
            CurrencyCode = "USD",
            ActivateImmediately = true
        })).ResultObject!;

        var card2 = (await _giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 50m,
            CurrencyCode = "USD",
            ActivateImmediately = true
        })).ResultObject!;

        // Redeem card1 ($50) on abandoned $120 invoice
        await CheckoutGiftCardHelper.RedeemSessionGiftCardsForInvoiceAsync(
            _giftCardService,
            _paymentService,
            (await _invoiceService.GetInvoiceAsync(abandoned.Id))!,
            new CheckoutSession
            {
                BasketId = abandoned.BasketId!.Value,
                AppliedGiftCards =
                [
                    new AppliedGiftCardSessionItem
                    {
                        GiftCardId = card1.Id,
                        Code = card1.Code,
                        MaskedCode = "****0001",
                        CurrencyCode = "USD",
                        AppliedAmount = 50m,
                        AvailableBalance = 50m
                    }
                ]
            },
            [],
            authenticatedCustomerId: null,
            CancellationToken.None);

        // Redeem card2 ($50) covering 100% of fullyPaidByGc ($50)
        await CheckoutGiftCardHelper.RedeemSessionGiftCardsForInvoiceAsync(
            _giftCardService,
            _paymentService,
            (await _invoiceService.GetInvoiceAsync(fullyPaidByGc.Id))!,
            new CheckoutSession
            {
                BasketId = fullyPaidByGc.BasketId!.Value,
                AppliedGiftCards =
                [
                    new AppliedGiftCardSessionItem
                    {
                        GiftCardId = card2.Id,
                        Code = card2.Code,
                        MaskedCode = "****0002",
                        CurrencyCode = "USD",
                        AppliedAmount = 50m,
                        AvailableBalance = 50m
                    }
                ]
            },
            [],
            authenticatedCustomerId: null,
            CancellationToken.None);

        (await _giftCardService.GetGiftCardAsync(card1.Id))!.CurrentBalance.ShouldBe(0m);
        _fixture.DbContext.ChangeTracker.Clear();

        // Act: expiration sweep runs
        var expiredCount = await _expirationService.ExpireUnpaidCheckoutInvoicesAsync(TimeSpan.FromHours(24));

        // Assert: only the abandoned split-tender invoice expired; card1 restored, stock released (3 -> 1)
        expiredCount.ShouldBe(1);

        _fixture.DbContext.ChangeTracker.Clear();
        var reloadedAbandoned = await _fixture.DbContext.Invoices
            .AsNoTracking()
            .Include(i => i.Payments)
            .Include(i => i.Orders)
            .SingleAsync(i => i.Id == abandoned.Id);
        reloadedAbandoned.IsCancelled.ShouldBeTrue();
        reloadedAbandoned.Orders!.Single().Status.ShouldBe(OrderStatus.Cancelled);
        reloadedAbandoned.Payments!.Single().CaptureStatus.ShouldBe(PaymentCaptureStatus.Voided);
        reloadedAbandoned.Payments!.Single().PaymentSuccess.ShouldBeFalse();

        var restoredCard1 = (await _giftCardService.GetGiftCardAsync(card1.Id))!;
        restoredCard1.CurrentBalance.ShouldBe(50m);
        restoredCard1.Status.ShouldBe(GiftCardStatus.Active);

        // Fully gift-card-paid invoice remains untouched
        var reloadedFullGc = await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync(i => i.Id == fullyPaidByGc.Id);
        reloadedFullGc.IsCancelled.ShouldBeFalse();
        (await _giftCardService.GetGiftCardAsync(card2.Id))!.CurrentBalance.ShouldBe(0m);

        var pw = await _fixture.DbContext.ProductWarehouses.AsNoTracking()
            .SingleAsync(x => x.ProductId == product.Id && x.WarehouseId == warehouse.Id);
        pw.ReservedStock.ShouldBe(1);
    }

    #endregion

    #region BUG-07 — Split tender with authorize-only primary provider

    [Fact]
    public async Task BUG07_SplitTenderWithAuthorizeOnlyPrimary_SucceedsWithoutCompensatingGiftCard()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Auth WH", "US");
        var shippingOption = dataBuilder.CreateShippingOption("Ground", warehouse, fixedCost: 0m);
        var taxGroup = dataBuilder.CreateTaxGroup("Zero", 0m);
        var productRoot = dataBuilder.CreateProductRoot("Auth Item", taxGroup);
        var product = dataBuilder.CreateProduct("Auth Variant", productRoot, price: 100m);
        dataBuilder.AddWarehouseToProductRoot(productRoot, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 10, trackStock: true);
        var customer = dataBuilder.CreateCustomer("authsplit@example.com", "Auth", "Buyer");

        var basket = _checkoutService.CreateBasket("USD");
        var basketItem = _checkoutService.CreateLineItem(product, 1);
        await _checkoutService.AddToBasketAsync(basket, basketItem, "US");
        basket.BillingAddress = dataBuilder.CreateTestAddress(email: customer.Email, countryCode: "US");
        basket.ShippingAddress = dataBuilder.CreateTestAddress(email: customer.Email, countryCode: "US");
        _fixture.DbContext.Baskets.Add(basket);

        var invoice = dataBuilder.CreateInvoice(customerEmail: customer.Email, total: 100m, customer: customer);
        invoice.BasketId = basket.Id;
        invoice.SubTotal = 100m;
        invoice.Tax = 0m;
        invoice.BillingAddress = dataBuilder.CreateTestAddress(email: customer.Email, countryCode: "US");
        invoice.ShippingAddress = dataBuilder.CreateTestAddress(email: customer.Email, countryCode: "US");
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        dataBuilder.CreateLineItem(order, product, quantity: 1, amount: 100m);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var giftCard = (await _giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 20m,
            CurrencyCode = "USD",
            ActivateImmediately = true
        })).ResultObject!;

        // Attach basket & gift card to session
        _checkoutSessionService.CacheBasket(basket);
        await _checkoutSessionService.SetInvoiceIdAsync(basket.Id, invoice.Id);
        await _checkoutSessionService.SaveAppliedGiftCardsAsync(basket.Id,
        [
            new AppliedGiftCardSessionItem
            {
                GiftCardId = giftCard.Id,
                Code = giftCard.Code,
                MaskedCode = "****7777",
                CurrencyCode = "USD",
                AppliedAmount = 20m,
                AvailableBalance = 20m
            }
        ]);

        // Mock authorize-only primary provider charging remaining $80
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "auth-gateway",
            DisplayName = "Auth Gateway",
            SupportsAuthAndCapture = true
        });
        providerMock.Setup(x => x.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = "cards",
                DisplayName = "Cards",
                IntegrationType = PaymentIntegrationType.HostedFields,
                ShowInCheckoutByDefault = true
            }
        ]);
        providerMock
            .Setup(x => x.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessPaymentRequest req, CancellationToken _) =>
                PaymentResult.Authorized($"auth_{Guid.NewGuid():N}", req.Amount ?? 80m));

        var pmMock = CreateProviderManagerMock("auth-gateway", providerMock.Object);
        var paymentService = CreatePaymentService(pmMock.Object);
        var guardService = CreateGuardService(paymentService);

        var orchestration = new CheckoutPaymentsOrchestrationService(
            pmMock.Object,
            paymentService,
            _fixture.GetService<ISavedPaymentMethodService>(),
            _invoiceService,
            _checkoutService,
            _checkoutSessionService,
            _fixture.GetService<ICustomerService>(),
            _fixture.GetService<IStorefrontContextService>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            Mock.Of<IMemberManager>(),
            _fixture.GetService<IHttpContextAccessor>(),
            guardService,
            Mock.Of<ICheckoutExpressPaymentService>(),
            Mock.Of<ICheckoutSavedPaymentService>(),
            NullLogger<CheckoutPaymentsOrchestrationService>.Instance,
            giftCardService: _giftCardService);

        // Act
        var apiResult = await orchestration.ProcessPaymentAsync(new ProcessPaymentDto
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "auth-gateway",
            MethodAlias = "cards",
            PaymentMethodToken = "tok_auth_only"
        });

        // Assert: succeeds, gift card NOT refunded, both GC ($20 captured) + primary ($80 authorized) recorded
        apiResult.StatusCode.ShouldBe(StatusCodes.Status200OK);
        var dto = apiResult.Payload.ShouldBeOfType<ProcessPaymentResultDto>();
        dto.Success.ShouldBeTrue(dto.ErrorMessage);
        dto.RedirectUrl.ShouldNotBeNullOrWhiteSpace();

        (await _giftCardService.GetGiftCardAsync(giftCard.Id))!.CurrentBalance.ShouldBe(0m);

        var payments = (await paymentService.GetPaymentsForInvoiceAsync(invoice.Id)).ToList();
        var statusDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode
        });
        statusDetails.TotalPaid.ShouldBe(20m);
        statusDetails.TotalAuthorized.ShouldBe(80m);
        statusDetails.BalanceDue.ShouldBe(80m);

        // Guard must block a duplicate payment attempt against this covered split-tender invoice
        var reloadedInvoice = (await _invoiceService.GetInvoiceAsync(invoice.Id))!;
        guardService.ValidateInvoicePayable(reloadedInvoice).ShouldNotBeNull();
    }

    #endregion

    #region ASYNC-08 — Saved payment holds invoice lock across charge and recording

    [Fact]
    public async Task ASYNC08_SavedPaymentCharge_HoldsInvoiceLockAcrossChargeAndRecording_BlockingConcurrentPayment()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer("savedlock@example.com");
        var invoice = dataBuilder.CreateInvoice(total: 75m, customer: customer);
        var savedMethod = dataBuilder.CreateSavedPaymentMethod(customer, providerAlias: "vault-lock");
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var vaultProviderMock = new Mock<IPaymentProvider>();
        vaultProviderMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "vault-lock",
            DisplayName = "Vault Lock Provider",
            SupportsVaultedPayments = true
        });
        vaultProviderMock
            .Setup(x => x.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentResult.Completed($"txn-vault-{Guid.NewGuid():N}", 75m));

        var cardProviderCalls = 0;
        var cardProviderMock = new Mock<IPaymentProvider>();
        cardProviderMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "card-lock",
            DisplayName = "Card Lock Provider"
        });
        cardProviderMock.Setup(x => x.GetAvailablePaymentMethods()).Returns([]);
        cardProviderMock
            .Setup(x => x.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                Interlocked.Increment(ref cardProviderCalls);
                return PaymentResult.Completed($"txn-card-{Guid.NewGuid():N}", 75m);
            });

        var pmMock = new Mock<IPaymentProviderManager>();
        pmMock
            .Setup(x => x.GetProviderAsync("vault-lock", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(vaultProviderMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = "vault-lock",
                DisplayName = "Vault Lock Provider",
                IsEnabled = true,
                IsVaultingEnabled = true
            }));
        pmMock
            .Setup(x => x.GetProviderAsync("card-lock", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(cardProviderMock.Object, new PaymentProviderSetting
            {
                ProviderAlias = "card-lock",
                DisplayName = "Card Lock Provider",
                IsEnabled = true
            }));

        var realPaymentService = CreatePaymentService(pmMock.Object);

        // Wrap RecordPaymentAsync to pause between provider charge completion and DB write,
        // proving the invoice payment lock stays held throughout recording.
        var recordingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayedRecordingPaymentService = new Mock<IPaymentService>();
        delayedRecordingPaymentService
            .Setup(x => x.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
            .Returns((CalculatePaymentStatusParameters p) => realPaymentService.CalculatePaymentStatus(p));
        delayedRecordingPaymentService
            .Setup(x => x.RecordPaymentAsync(It.IsAny<RecordPaymentParameters>(), It.IsAny<CancellationToken>()))
            .Returns(async (RecordPaymentParameters p, CancellationToken ct) =>
            {
                recordingStarted.TrySetResult();
                await Task.Delay(120, ct);
                return await realPaymentService.RecordPaymentAsync(p, ct);
            });

        var savedService = new SavedPaymentMethodService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            pmMock.Object,
            _fixture.GetService<ICustomerService>(),
            _fixture.GetService<SavedPaymentMethodFactory>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IPaymentIdempotencyService>(),
            NullLogger<SavedPaymentMethodService>.Instance,
            delayedRecordingPaymentService.Object);

        CrudResult<Payment>? recordedInsideLock = null;
        var savedChargeTask = Task.Run(() => savedService.ChargeAsync(new ChargeSavedMethodParameters
        {
            InvoiceId = invoice.Id,
            SavedPaymentMethodId = savedMethod.Id,
            Amount = 75m,
            RecordPaymentInsideLock = true,
            OnPaymentRecorded = r => recordedInsideLock = r
        }));

        // Wait until ChargeVaultedMethodAsync has returned and RecordPaymentAsync is actively in-flight
        await recordingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Fire concurrent standard payment on the same invoice during the charge->record window
        var concurrentCardTask = Task.Run(() => realPaymentService.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "card-lock",
            Amount = 75m
        }));

        var savedResult = await savedChargeTask;
        var cardResult = await concurrentCardTask;

        savedResult.Success.ShouldBeTrue();
        recordedInsideLock.ShouldNotBeNull();
        recordedInsideLock!.Success.ShouldBeTrue();

        cardResult.Success.ShouldBeFalse();
        cardProviderCalls.ShouldBe(0);

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Payments.CountAsync(p => p.InvoiceId == invoice.Id && p.PaymentSuccess)).ShouldBe(1);
    }

    #endregion

    #region SEC-03 — Refund cap evaluated inside per-invoice lock & counts pending refunds

    [Fact]
    public async Task SEC03_ParallelRefundsAcrossTwoPaymentsOnSameInvoice_CannotExceedPerInvoiceCumulativeCap()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 200m);
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var payA = (await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "cap-test",
            TransactionId = $"tx-cap-a-{Guid.NewGuid():N}",
            Amount = 100m
        })).ResultObject!;

        var payB = (await _paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "cap-test",
            TransactionId = $"tx-cap-b-{Guid.NewGuid():N}",
            Amount = 100m
        })).ResultObject!;

        var providerRefundCalls = 0;
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "cap-test",
            DisplayName = "Cap Test Gateway",
            SupportsRefunds = true,
            SupportsPartialRefunds = true
        });
        providerMock.Setup(x => x.GetAvailablePaymentMethods()).Returns([]);
        providerMock
            .Setup(x => x.RefundPaymentAsync(It.IsAny<RefundRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (RefundRequest req, CancellationToken ct) =>
            {
                Interlocked.Increment(ref providerRefundCalls);
                await Task.Delay(75, ct);
                return RefundResult.Successful($"re-cap-{Guid.NewGuid():N}", req.Amount ?? 80m);
            });

        var pmMock = CreateProviderManagerMock("cap-test", providerMock.Object);
        var refundAuthService = CreateRefundAuthorizationService();
        var service = CreatePaymentService(pmMock.Object, refundAuthorizationService: refundAuthService);

        // Staff user capped at $100 cumulative per invoice
        var cappedUser = CreateCappedUser("cap:100|invoice");

        // Fire two parallel $80 refunds against TWO DIFFERENT payments on the same invoice ($80 + $80 = $160 > $100)
        var refundTaskA = Task.Run(() => service.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = payA.Id,
            Amount = 80m,
            Reason = "Parallel refund A",
            IdempotencyKey = $"idem-cap-a-{Guid.NewGuid():N}",
            AuthorizingUser = cappedUser
        }));
        var refundTaskB = Task.Run(() => service.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = payB.Id,
            Amount = 80m,
            Reason = "Parallel refund B",
            IdempotencyKey = $"idem-cap-b-{Guid.NewGuid():N}",
            AuthorizingUser = cappedUser
        }));

        var results = await Task.WhenAll(refundTaskA, refundTaskB);

        results.Count(r => r.Success).ShouldBe(1);
        results.Count(r => !r.Success).ShouldBe(1);
        providerRefundCalls.ShouldBe(1);
        results.Single(r => !r.Success).Messages
            .ShouldContain(m => m.Message != null && m.Message.Contains("refund limit", StringComparison.OrdinalIgnoreCase));

        _fixture.DbContext.ChangeTracker.Clear();
        var refundAmounts = await _fixture.DbContext.Payments
            .AsNoTracking()
            .Where(p => p.InvoiceId == invoice.Id &&
                        (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund))
            .Select(p => p.Amount)
            .ToListAsync();
        var totalRefunded = refundAmounts.Sum(a => Math.Abs(a));
        totalRefunded.ShouldBe(80m);
    }

    [Fact]
    public async Task SEC03_RefundAuthorizationService_CountsPendingNonVoidedRefundRowsTowardCumulativeCap()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 200m);
        invoice.CurrencyCode = "USD";
        invoice.StoreCurrencyCode = "USD";

        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = 200m,
            CurrencyCode = "USD",
            AmountInStoreCurrency = 200m,
            PaymentType = PaymentType.Payment,
            PaymentSuccess = true,
            TransactionId = $"tx-pendref-{Guid.NewGuid():N}"
        };
        var pendingRefund = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            ParentPaymentId = payment.Id,
            Amount = -70m,
            CurrencyCode = "USD",
            AmountInStoreCurrency = -70m,
            PaymentType = PaymentType.PartialRefund,
            PaymentSuccess = false,
            CaptureStatus = PaymentCaptureStatus.Authorized,
            TransactionId = $"re-pend-{Guid.NewGuid():N}"
        };
        invoice.Payments ??= [];
        invoice.Payments.Add(payment);
        invoice.Payments.Add(pendingRefund);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var refundAuthService = CreateRefundAuthorizationService();
        var cappedUser = CreateCappedUser("cap:100|invoice");

        var decision = await refundAuthService.AuthorizeRefundAsync(new AuthorizeRefundParameters
        {
            User = cappedUser,
            PaymentId = payment.Id,
            RequestedAmount = 40m
        });

        decision.IsAllowed.ShouldBeFalse();
        decision.ExistingRefundedInStoreCurrency.ShouldBe(70m);
    }

    #endregion

    #region ASYNC-06 — Atomic SQL claim for deferred invoice notifications

    [Fact]
    public async Task ASYNC06_PublishDeferredInvoiceNotificationsAsync_ConcurrentCallsPublishAtMostOnce()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 120m);
        invoice.ExtendedData["OriginalKey"] = "Preserved";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var invoiceSavedCount = 0;
        var publisherMock = new Mock<IMerchelloNotificationPublisher>();
        publisherMock
            .Setup(p => p.PublishAsync(It.IsAny<InvoiceSavedNotification>(), It.IsAny<CancellationToken>()))
            .Callback(() => Interlocked.Increment(ref invoiceSavedCount))
            .Returns(Task.CompletedTask);

        var invoiceService = CreateInvoiceService(publisherMock.Object);

        await Task.WhenAll(
            Task.Run(() => invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id)),
            Task.Run(() => invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id)),
            Task.Run(() => invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id)));

        // Replay sequentially as well (simulating another web node arriving later)
        await invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id);

        invoiceSavedCount.ShouldBe(1);

        _fixture.DbContext.ChangeTracker.Clear();
        var persisted = await _fixture.DbContext.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        persisted.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.NotificationsPublished).ShouldBeTrue();
        persisted.ExtendedData["OriginalKey"].UnwrapJsonElement().ShouldNotBeNull().ToString().ShouldBe("Preserved");
    }

    #endregion

    #region Helpers

    private PaymentService CreatePaymentService(
        IPaymentProviderManager providerManager,
        IMerchelloNotificationPublisher? notificationPublisher = null,
        IRefundAuthorizationService? refundAuthorizationService = null) =>
        new(
            providerManager,
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<PaymentFactory>(),
            _fixture.GetService<ICurrencyService>(),
            notificationPublisher ?? _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IRateLimiter>(),
            _fixture.GetService<IPaymentIdempotencyService>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<PaymentService>.Instance,
            refundAuthorizationService: refundAuthorizationService);

    private InvoiceService CreateInvoiceService(IMerchelloNotificationPublisher notificationPublisher) =>
        new(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IShippingService>(),
            _fixture.GetService<IShippingCostResolver>(),
            _fixture.GetService<IShippingProviderManager>(),
            _fixture.GetService<IInventoryService>(),
            _fixture.GetService<IOrderStatusHandler>(),
            _paymentService,
            _fixture.GetService<ICustomerService>(),
            new Lazy<ICheckoutDiscountService>(() => _fixture.GetService<ICheckoutDiscountService>()),
            notificationPublisher,
            _fixture.GetService<IExchangeRateCache>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<ILineItemService>(),
            _fixture.GetService<IDiscountService>(),
            _fixture.GetService<ITaxProviderManager>(),
            _fixture.GetService<InvoiceFactory>(),
            _fixture.GetService<OrderFactory>(),
            _fixture.GetService<LineItemFactory>(),
            _fixture.GetService<AddressFactory>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<InvoiceService>.Instance);

    private CheckoutPaymentGuardService CreateGuardService(IPaymentService? paymentService = null) =>
        new(
            paymentService ?? _paymentService,
            _checkoutService,
            _checkoutSessionService,
            _fixture.GetService<ICustomerService>(),
            _fixture.GetService<IPostPurchaseUpsellService>(),
            _fixture.GetService<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            Mock.Of<IMemberManager>(),
            _fixture.GetService<IHttpContextAccessor>(),
            NullLogger<CheckoutPaymentGuardService>.Instance);

    private RefundAuthorizationService CreateRefundAuthorizationService()
    {
        var authOptions = new MerchelloAuthorizationOptions { EnforcementMode = MerchelloAuthorizationEnforcementMode.Enforce };
        var monitor = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        monitor.SetupGet(m => m.CurrentValue).Returns(authOptions);
        var evaluator = new MerchelloPermissionEvaluator(monitor.Object);

        return new RefundAuthorizationService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            evaluator,
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IExchangeRateCache>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            monitor.Object,
            NullLogger<RefundAuthorizationService>.Instance);
    }

    private static Mock<IPaymentProviderManager> CreateProviderManagerMock(string alias, IPaymentProvider provider)
    {
        var setting = new PaymentProviderSetting
        {
            ProviderAlias = alias,
            DisplayName = provider.Metadata?.DisplayName ?? alias,
            IsEnabled = true
        };
        var registered = new RegisteredPaymentProvider(provider, setting);
        var pmMock = new Mock<IPaymentProviderManager>();
        pmMock
            .Setup(m => m.GetProviderAsync(alias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(registered);
        return pmMock;
    }

    private static IUser CreateCappedUser(string capToken)
    {
        var group = new Mock<IReadOnlyUserGroup>();
        group.SetupGet(g => g.Alias).Returns("support");
        group.SetupGet(g => g.Permissions).Returns(new HashSet<string>(
            [MerchelloPermissions.Orders.Read, MerchelloPermissions.Payments.Refund],
            StringComparer.OrdinalIgnoreCase));
        group.SetupGet(g => g.GranularPermissions).Returns(new HashSet<IGranularPermission>
        {
            new MerchelloRefundCapGranularPermission { Permission = capToken }
        });

        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns("capped-support");
        user.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        user.SetupGet(u => u.Groups).Returns([group.Object]);
        return user.Object;
    }

    [NotificationHandlerPriority(1000)]
    private sealed class RecordingPaymentCreatedHandler(
        string name,
        List<(string Name, bool TokenCancelled)> log) : INotificationAsyncHandler<PaymentCreatedNotification>
    {
        public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken cancellationToken)
        {
            log.Add((name, cancellationToken.IsCancellationRequested));
            return Task.CompletedTask;
        }
    }

    [NotificationHandlerPriority(2000)]
    private sealed class SecondRecordingPaymentCreatedHandler(
        string name,
        List<(string Name, bool TokenCancelled)> log) : INotificationAsyncHandler<PaymentCreatedNotification>
    {
        public Task HandleAsync(PaymentCreatedNotification notification, CancellationToken cancellationToken)
        {
            log.Add((name, cancellationToken.IsCancellationRequested));
            return Task.CompletedTask;
        }
    }

    #endregion
}
