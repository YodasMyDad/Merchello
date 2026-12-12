using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Subscription;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Factories;
using Merchello.Core.Subscriptions.Handlers;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Interfaces;
using Merchello.Core.Subscriptions.Providers.Models;
using Merchello.Core.Subscriptions.Services;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// Regression tests for Audit Batch B20:
/// - S07-12: Owning-store scope entry before IPaymentProviderManager resolution and CancellationToken.None
///           post-gateway persistence in SubscriptionService.
/// - S07-18: Settled Paid + PaymentType.Payment verification in SubscriptionCheckoutHandler and
///           terminal Cancelled/Ended webhook regression guards in SubscriptionService.
/// </summary>
[Collection("Integration Tests")]
public class AuditBatchB20SubscriptionsScopePersistenceAndWebhooksTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB20SubscriptionsScopePersistenceAndWebhooksTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task S07_12_AllStoresOperations_EnterOwningStoreScopeBeforeResolvingPaymentProvider()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        var storeBResult = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B Subs",
            StoreKey = "store-b-subs",
            StoreCurrencyCode = "GBP"
        });
        storeBResult.Success.ShouldBeTrue();
        var storeB = storeBResult.ResultObject!;

        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("storeb-sub@test.com");
        var root = builder.CreateProductRoot("Store B Plan");
        var product = builder.CreateProduct("Store B Plan", root, price: 25m);
        await builder.SaveChangesAsync();

        var sub = new Subscription
        {
            StoreId = storeB.Id,
            CustomerId = customer.Id,
            ProductId = product.Id,
            PlanName = "Store B Plan",
            PaymentProviderAlias = "stripe",
            ProviderSubscriptionId = "sub_store_b_scope_1",
            ProviderCustomerId = "cus_store_b_1",
            Status = SubscriptionStatus.Active,
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Amount = 25m,
            AmountInStoreCurrency = 25m,
            CurrencyCode = "GBP",
            Quantity = 1
        };

        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.Subscriptions.Add(sub);
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var providerMock = new Mock<IPaymentProvider>();
        var subProviderMock = providerMock.As<ISubscriptionPaymentProvider>();
        subProviderMock.SetupGet(p => p.SubscriptionCapabilities).Returns(new SubscriptionProviderCapabilities
        {
            SupportsPause = true,
            SupportsCancelAtPeriodEnd = true,
            SupportsQuantityChange = true,
            SupportsCustomerPortal = true
        });
        subProviderMock.Setup(p => p.PauseSubscriptionAsync(It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProviderSubscriptionResult.Succeeded("sub_store_b_scope_1", SubscriptionStatus.Paused));
        subProviderMock.Setup(p => p.ResumeSubscriptionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProviderSubscriptionResult.Succeeded("sub_store_b_scope_1", SubscriptionStatus.Active));
        subProviderMock.Setup(p => p.UpdateSubscriptionQuantityAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProviderSubscriptionResult.Succeeded("sub_store_b_scope_1", SubscriptionStatus.Active));
        subProviderMock.Setup(p => p.CreateCustomerPortalSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProviderPortalSessionResult.Succeeded("https://billing.stripe.com/session/store-b"));
        subProviderMock.Setup(p => p.CancelSubscriptionAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProviderSubscriptionResult.Succeeded("sub_store_b_scope_1", SubscriptionStatus.Cancelled));

        var observedStoreIds = new List<Guid?>();
        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProviderAsync("stripe", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                observedStoreIds.Add(storeContext.CurrentStoreId);
                return new RegisteredPaymentProvider(providerMock.Object, setting: null);
            });

        var subscriptionService = new SubscriptionService(
            scopeProvider,
            _fixture.GetService<SubscriptionFactory>(),
            _fixture.GetService<InvoiceFactory>(),
            _fixture.GetService<PaymentFactory>(),
            providerManagerMock.Object,
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IExchangeRateCache>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            NullLogger<SubscriptionService>.Instance,
            storeSettingsService: null,
            storeContext: storeContext);

        // Execute all 5 lifecycle operations from All Stores mode (CurrentStoreId == null)
        using (storeContext.BeginAllStoresScope())
        {
            storeContext.IsAllStoresScope.ShouldBeTrue();
            storeContext.CurrentStoreId.ShouldBe(Guid.Empty);

            (await subscriptionService.PauseAsync(sub.Id)).Success.ShouldBeTrue();
            (await subscriptionService.ResumeAsync(sub.Id)).Success.ShouldBeTrue();
            (await subscriptionService.UpdateQuantityAsync(sub.Id, 3)).Success.ShouldBeTrue();
            (await subscriptionService.CreateCustomerPortalUrlAsync(sub.Id, "https://storeb.example/account")).Success.ShouldBeTrue();
            (await subscriptionService.CancelAsync(sub.Id, cancelAtPeriodEnd: false, reason: "Done")).Success.ShouldBeTrue();
        }

        observedStoreIds.Count.ShouldBe(5);
        observedStoreIds.ShouldAllBe(id => id == storeB.Id);
    }

    [Fact]
    public async Task S07_12_PostGatewayPersistence_CommitsEvenWhenCallerTokenCancelsDuringGatewayCall()
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("disconnect@test.com");
        var root = builder.CreateProductRoot("Disconnect Plan");
        var product = builder.CreateProduct("Disconnect Plan", root, price: 20m);
        await builder.SaveChangesAsync();

        var sub = new Subscription
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PlanName = "Disconnect Plan",
            PaymentProviderAlias = "stripe",
            ProviderSubscriptionId = "sub_disconnect_1",
            Status = SubscriptionStatus.Active,
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Amount = 20m,
            CurrencyCode = "USD",
            Quantity = 1
        };

        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.Subscriptions.Add(sub);
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        CancellationTokenSource? activeCts = null;
        var providerMock = new Mock<IPaymentProvider>();
        var subProviderMock = providerMock.As<ISubscriptionPaymentProvider>();
        subProviderMock.SetupGet(p => p.SubscriptionCapabilities).Returns(new SubscriptionProviderCapabilities
        {
            SupportsPause = true,
            SupportsCancelAtPeriodEnd = true,
            SupportsQuantityChange = true
        });
        subProviderMock.Setup(p => p.PauseSubscriptionAsync(It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                activeCts!.Cancel();
                return ProviderSubscriptionResult.Succeeded("sub_disconnect_1", SubscriptionStatus.Paused);
            });
        subProviderMock.Setup(p => p.ResumeSubscriptionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                activeCts!.Cancel();
                return ProviderSubscriptionResult.Succeeded("sub_disconnect_1", SubscriptionStatus.Active);
            });
        subProviderMock.Setup(p => p.UpdateSubscriptionQuantityAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                activeCts!.Cancel();
                return ProviderSubscriptionResult.Succeeded("sub_disconnect_1", SubscriptionStatus.Active);
            });
        subProviderMock.Setup(p => p.CancelSubscriptionAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                activeCts!.Cancel();
                return ProviderSubscriptionResult.Succeeded("sub_disconnect_1", SubscriptionStatus.Cancelled);
            });

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProviderAsync("stripe", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(providerMock.Object, setting: null));

        var notificationTokens = new List<CancellationToken>();
        var notifierMock = new Mock<IMerchelloNotificationPublisher>();
        notifierMock
            .Setup(n => n.PublishCancelableAsync(It.IsAny<SubscriptionCancellingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        notifierMock
            .Setup(n => n.PublishAsync(It.IsAny<SubscriptionPausedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<SubscriptionPausedNotification, CancellationToken>((_, ct) => notificationTokens.Add(ct))
            .Returns(Task.CompletedTask);
        notifierMock
            .Setup(n => n.PublishAsync(It.IsAny<SubscriptionResumedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<SubscriptionResumedNotification, CancellationToken>((_, ct) => notificationTokens.Add(ct))
            .Returns(Task.CompletedTask);
        notifierMock
            .Setup(n => n.PublishAsync(It.IsAny<SubscriptionCancelledNotification>(), It.IsAny<CancellationToken>()))
            .Callback<SubscriptionCancelledNotification, CancellationToken>((_, ct) => notificationTokens.Add(ct))
            .Returns(Task.CompletedTask);

        var subscriptionService = new SubscriptionService(
            scopeProvider,
            _fixture.GetService<SubscriptionFactory>(),
            _fixture.GetService<InvoiceFactory>(),
            _fixture.GetService<PaymentFactory>(),
            providerManagerMock.Object,
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IExchangeRateCache>(),
            notifierMock.Object,
            NullLogger<SubscriptionService>.Instance);

        using (activeCts = new CancellationTokenSource())
        {
            var pauseRes = await subscriptionService.PauseAsync(sub.Id, ct: activeCts.Token);
            pauseRes.Success.ShouldBeTrue();
            pauseRes.ResultObject!.Status.ShouldBe(SubscriptionStatus.Paused);
        }

        using (activeCts = new CancellationTokenSource())
        {
            var resumeRes = await subscriptionService.ResumeAsync(sub.Id, ct: activeCts.Token);
            resumeRes.Success.ShouldBeTrue();
            resumeRes.ResultObject!.Status.ShouldBe(SubscriptionStatus.Active);
        }

        using (activeCts = new CancellationTokenSource())
        {
            var qtyRes = await subscriptionService.UpdateQuantityAsync(sub.Id, 5, ct: activeCts.Token);
            qtyRes.Success.ShouldBeTrue();
            qtyRes.ResultObject!.Quantity.ShouldBe(5);
        }

        using (activeCts = new CancellationTokenSource())
        {
            var cancelRes = await subscriptionService.CancelAsync(sub.Id, cancelAtPeriodEnd: false, reason: "Disconnect", ct: activeCts.Token);
            cancelRes.Success.ShouldBeTrue();
            cancelRes.ResultObject!.Status.ShouldBe(SubscriptionStatus.Cancelled);
        }

        notificationTokens.Count.ShouldBe(3);
        notificationTokens.ShouldAllBe(ct => !ct.CanBeCanceled);

        // Verify persisted DB state matches gateway
        using var verifyScope = scopeProvider.CreateScope();
        var reloaded = await verifyScope.ExecuteWithContextAsync(async db =>
            await db.Subscriptions.AsNoTracking().FirstAsync(s => s.Id == sub.Id));
        verifyScope.Complete();
        reloaded.Quantity.ShouldBe(5);
        reloaded.Status.ShouldBe(SubscriptionStatus.Cancelled);
    }

    [Fact]
    public async Task S07_18_SubscriptionCheckoutHandler_RequiresSettledPaidPrimaryPayment()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "US");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var customer = builder.CreateCustomer("partial-sub@test.com");
        var root = builder.CreateProductRoot("Annual Plan");
        var product = builder.CreateProduct("Annual Plan", root, price: 100m);
        var invoice = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        invoice.CurrencyCode = "USD";
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Pending);
        var line = builder.CreateLineItem(order, product, quantity: 1, amount: 100m, taxRate: 0m);
        line.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;

        // Persist a partial payment ($40 of $100)
        var partialPayment = builder.CreatePayment(invoice, amount: 40m, currencyCode: "USD");
        partialPayment.PaymentProviderAlias = "stripe";
        partialPayment.PaymentType = PaymentType.Payment;
        partialPayment.CaptureStatus = PaymentCaptureStatus.Captured;
        partialPayment.PaymentSuccess = true;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var createCount = 0;
        var subServiceMock = new Mock<ISubscriptionService>();
        subServiceMock
            .Setup(s => s.CreateSubscriptionAsync(It.IsAny<CreateSubscriptionParameters>(), It.IsAny<CancellationToken>()))
            .Callback(() => Interlocked.Increment(ref createCount))
            .ReturnsAsync(new CrudResult<Subscription> { ResultObject = new Subscription() });

        var handler = new SubscriptionCheckoutHandler(
            _fixture.GetService<IInvoiceService>(),
            subServiceMock.Object,
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            NullLogger<SubscriptionCheckoutHandler>.Instance,
            currencyService: _fixture.GetService<ICurrencyService>(),
            paymentService: _fixture.GetService<IPaymentService>());

        // 1. Partial payment ($40 / $100) -> MUST NOT provision
        await handler.HandleAsync(new PaymentCreatedNotification(partialPayment), CancellationToken.None);
        createCount.ShouldBe(0);

        // 2. Refund notification -> MUST NOT provision
        var refund = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = -40m,
            CurrencyCode = "USD",
            PaymentProviderAlias = "stripe",
            PaymentType = PaymentType.Refund,
            PaymentSuccess = true
        };
        await handler.HandleAsync(new PaymentCreatedNotification(refund), CancellationToken.None);
        createCount.ShouldBe(0);

        // 3. Voided payment notification -> MUST NOT provision
        var voided = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = 100m,
            CurrencyCode = "USD",
            PaymentProviderAlias = "stripe",
            PaymentType = PaymentType.Payment,
            CaptureStatus = PaymentCaptureStatus.Voided,
            PaymentSuccess = true
        };
        await handler.HandleAsync(new PaymentCreatedNotification(voided), CancellationToken.None);
        createCount.ShouldBe(0);

        // 4. Settling balance payment ($60 -> total $100 == Paid) -> MUST provision once
        var finalPayment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Amount = 60m,
            CurrencyCode = "USD",
            PaymentProviderAlias = "stripe",
            PaymentType = PaymentType.Payment,
            CaptureStatus = PaymentCaptureStatus.Captured,
            PaymentSuccess = true
        };
        await handler.HandleAsync(new PaymentCreatedNotification(finalPayment), CancellationToken.None);
        createCount.ShouldBe(1);
    }

    [Fact]
    public async Task S07_18_Webhooks_RejectOutOfOrderRegressionsFromCancelledAndEnded()
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("terminal-webhook@test.com");
        var root = builder.CreateProductRoot("Terminal Plan");
        var product = builder.CreateProduct("Terminal Plan", root, price: 15m);
        await builder.SaveChangesAsync();

        var cancelledSub = new Subscription
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PlanName = "Terminal Plan",
            PaymentProviderAlias = "stripe",
            ProviderSubscriptionId = "sub_terminal_cancelled",
            Status = SubscriptionStatus.Cancelled,
            CancelledAt = DateTime.UtcNow.AddMinutes(-5),
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Amount = 15m,
            CurrencyCode = "USD"
        };

        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.Subscriptions.Add(cancelledSub);
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var publishedNotifications = new List<string>();
        var notifierMock = new Mock<IMerchelloNotificationPublisher>();
        notifierMock
            .Setup(n => n.PublishAsync(It.IsAny<SubscriptionPaymentFailedNotification>(), It.IsAny<CancellationToken>()))
            .Callback(() => publishedNotifications.Add("PaymentFailed"))
            .Returns(Task.CompletedTask);
        notifierMock
            .Setup(n => n.PublishAsync(It.IsAny<SubscriptionResumedNotification>(), It.IsAny<CancellationToken>()))
            .Callback(() => publishedNotifications.Add("Resumed"))
            .Returns(Task.CompletedTask);
        notifierMock
            .Setup(n => n.PublishAsync(It.IsAny<SubscriptionPausedNotification>(), It.IsAny<CancellationToken>()))
            .Callback(() => publishedNotifications.Add("Paused"))
            .Returns(Task.CompletedTask);
        notifierMock
            .Setup(n => n.PublishAsync(It.IsAny<SubscriptionEndedNotification>(), It.IsAny<CancellationToken>()))
            .Callback(() => publishedNotifications.Add("Ended"))
            .Returns(Task.CompletedTask);
        notifierMock
            .Setup(n => n.PublishAsync(It.IsAny<SubscriptionCancelledNotification>(), It.IsAny<CancellationToken>()))
            .Callback(() => publishedNotifications.Add("Cancelled"))
            .Returns(Task.CompletedTask);

        var subscriptionService = new SubscriptionService(
            scopeProvider,
            _fixture.GetService<SubscriptionFactory>(),
            _fixture.GetService<InvoiceFactory>(),
            _fixture.GetService<PaymentFactory>(),
            _fixture.GetService<IPaymentProviderManager>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IExchangeRateCache>(),
            notifierMock.Object,
            NullLogger<SubscriptionService>.Instance);

        var webhookData = new SubscriptionWebhookData
        {
            ProviderSubscriptionId = "sub_terminal_cancelled"
        };

        // 1. Delayed payment-failed webhook on Cancelled sub -> ignored, status stays Cancelled, no notification
        var failedRes = await subscriptionService.ProcessPaymentFailedWebhookAsync("stripe", webhookData, "Card declined");
        failedRes.Success.ShouldBeTrue();
        failedRes.ResultObject!.Status.ShouldBe(SubscriptionStatus.Cancelled);

        // 2. Delayed Active status webhook on Cancelled sub -> ignored, status stays Cancelled, no notification
        var activeRes = await subscriptionService.ProcessStatusWebhookAsync("stripe", webhookData, SubscriptionStatus.Active);
        activeRes.Success.ShouldBeTrue();
        activeRes.ResultObject!.Status.ShouldBe(SubscriptionStatus.Cancelled);

        // 3. Delayed Paused status webhook on Cancelled sub -> ignored
        var pausedRes = await subscriptionService.ProcessStatusWebhookAsync("stripe", webhookData, SubscriptionStatus.Paused);
        pausedRes.Success.ShouldBeTrue();
        pausedRes.ResultObject!.Status.ShouldBe(SubscriptionStatus.Cancelled);

        publishedNotifications.ShouldBeEmpty();

        // 4. Natural Cancelled -> Ended transition IS allowed and fires SubscriptionEndedNotification
        var endedRes = await subscriptionService.ProcessStatusWebhookAsync("stripe", webhookData, SubscriptionStatus.Ended);
        endedRes.Success.ShouldBeTrue();
        endedRes.ResultObject!.Status.ShouldBe(SubscriptionStatus.Ended);
        publishedNotifications.ShouldBe(["Ended"]);

        // 5. Out-of-order Active or Cancelled webhook on Ended sub -> ignored, stays Ended
        var postEndActive = await subscriptionService.ProcessStatusWebhookAsync("stripe", webhookData, SubscriptionStatus.Active);
        postEndActive.ResultObject!.Status.ShouldBe(SubscriptionStatus.Ended);
        var postEndCancelled = await subscriptionService.ProcessStatusWebhookAsync("stripe", webhookData, SubscriptionStatus.Cancelled);
        postEndCancelled.ResultObject!.Status.ShouldBe(SubscriptionStatus.Ended);
        publishedNotifications.ShouldBe(["Ended"]);
    }
}
