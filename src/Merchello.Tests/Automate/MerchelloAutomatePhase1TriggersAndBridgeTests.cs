using Merchello.Automate.Bridge;
using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Triggers.Checkout;
using Merchello.Automate.Triggers.Inventory;
using Merchello.Automate.Triggers.Orders;
using Merchello.Automate.Triggers.Payments;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Cms.Core.Events;
using Xunit;

namespace Merchello.Tests.Automate;

public class MerchelloAutomatePhase1TriggersAndBridgeTests
{
    private static TriggerInfrastructure CreateInfra() =>
        new(new Mock<IEditableModelResolver>().Object);

    [Fact]
    public void OrderCreatedTrigger_FiltersByWarehouseSourceAndStoreCurrencyMinTotal()
    {
        var trigger = new OrderCreatedTrigger(CreateInfra());
        var warehouseId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var automationId = Guid.NewGuid();

        var bridge = new MerchelloAutomateOrderCreatedNotification
        {
            OrderId = Guid.NewGuid(),
            InvoiceId = Guid.NewGuid(),
            InvoiceNumber = "INV-100",
            WarehouseId = warehouseId,
            Status = "Pending",
            SourceType = "web",
            Total = 240m,
            CurrencyCode = "EUR",
            TotalInStoreCurrency = 200m,
            StoreCurrencyCode = "GBP",
            OriginRunId = runId,
            OriginAutomationChain = [automationId]
        };

        var triggerEvent = trigger.MapEvent(bridge).Single().ShouldBeOfType<TriggerEvent<OrderCreatedTriggerOutput>>();
        triggerEvent.OriginRunId.ShouldBe(runId);
        triggerEvent.OriginAutomationChain.ShouldBe([automationId]);
        triggerEvent.IdempotencyKey.ShouldStartWith($"{MerchelloAutomateConstants.TriggerAliases.OrderCreated}:");

        var matchingSettings = new OrderCreatedTriggerSettings
        {
            WarehouseId = warehouseId.ToString(),
            SourceType = "web",
            MinTotalInStoreCurrency = 150m
        };
        ((ITrigger)trigger).CanHandle(triggerEvent.Output, matchingSettings).ShouldBeTrue();

        var tooLowSettings = new OrderCreatedTriggerSettings { MinTotalInStoreCurrency = 250m };
        ((ITrigger)trigger).CanHandle(triggerEvent.Output, tooLowSettings).ShouldBeFalse();

        ((IAutomationOriginatedEventBehavior)matchingSettings).OnAutomationOriginated
            .ShouldBe(AutomationOriginatedEventBehavior.SkipOnCycle);
    }

    [Fact]
    public void InvoicePaidTrigger_GeneratesIdenticalIdempotencyKey_ForSameInvoice()
    {
        var trigger = new InvoicePaidTrigger(CreateInfra());
        var invoiceId = Guid.NewGuid();

        var ev1 = trigger.MapEvent(new MerchelloAutomateInvoicePaidNotification
        {
            InvoiceId = invoiceId,
            PaymentId = Guid.NewGuid(),
            PaymentProviderAlias = "stripe",
            TotalInStoreCurrency = 100m
        }).Single();

        var ev2 = trigger.MapEvent(new MerchelloAutomateInvoicePaidNotification
        {
            InvoiceId = invoiceId,
            PaymentId = Guid.NewGuid(),
            PaymentProviderAlias = "stripe",
            TotalInStoreCurrency = 100m
        }).Single();

        ev1.IdempotencyKey.ShouldBe(ev2.IdempotencyKey);
    }

    [Fact]
    public void PaymentFailedTrigger_ExcludesCancelledWhenConfigured()
    {
        var trigger = new PaymentFailedTrigger(CreateInfra());
        var bridge = new MerchelloAutomatePaymentFailedNotification
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "stripe",
            IsCancelled = true,
            Reason = "Customer cancelled"
        };

        var ev = trigger.MapEvent(bridge).Single().ShouldBeOfType<TriggerEvent<PaymentFailedTriggerOutput>>();

        ((ITrigger)trigger).CanHandle(ev.Output, new PaymentFailedTriggerSettings { ExcludeCancelled = true }).ShouldBeFalse();
        ((ITrigger)trigger).CanHandle(ev.Output, new PaymentFailedTriggerSettings { ExcludeCancelled = false }).ShouldBeTrue();
    }

    [Fact]
    public void LowStockAndAbandonedTriggers_FilterAccurately()
    {
        var lowStock = new LowStockTrigger(CreateInfra());
        var warehouseId = Guid.NewGuid();
        var stockEv = lowStock.MapEvent(new MerchelloAutomateLowStockNotification
        {
            ProductId = Guid.NewGuid(),
            WarehouseId = warehouseId,
            CurrentStock = 2,
            Threshold = 5
        }).Single().ShouldBeOfType<TriggerEvent<LowStockTriggerOutput>>();

        ((ITrigger)lowStock).CanHandle(stockEv.Output, new LowStockTriggerSettings { MaxStock = 0 }).ShouldBeFalse();
        ((ITrigger)lowStock).CanHandle(stockEv.Output, new LowStockTriggerSettings { MaxStock = 2, WarehouseId = warehouseId.ToString() }).ShouldBeTrue();

        var abandoned = new CheckoutAbandonedTrigger(CreateInfra());
        var abEv = abandoned.MapEvent(new MerchelloAutomateCheckoutAbandonedNotification
        {
            AbandonedCheckoutId = Guid.NewGuid(),
            Stage = "Final",
            EmailSequenceNumber = 3,
            BasketTotal = 180m,
            BasketTotalInStoreCurrency = 180m,
            CurrencyCode = "GBP"
        }).Single().ShouldBeOfType<TriggerEvent<CheckoutAbandonedTriggerOutput>>();

        ((ITrigger)abandoned).CanHandle(abEv.Output, new CheckoutAbandonedTriggerSettings { Stage = "Final", MinBasketTotalInStoreCurrency = 150m }).ShouldBeTrue();
        ((ITrigger)abandoned).CanHandle(abEv.Output, new CheckoutAbandonedTriggerSettings { Stage = "First" }).ShouldBeFalse();
    }

    [Fact]
    public async Task BridgeHandler_InvoicePaid_FiresOnPaidPaymentAndCapture_AndIgnoresUnpaidOrRefunds()
    {
        var invoiceId = Guid.NewGuid();
        var paymentService = new Mock<IPaymentService>();
        paymentService.Setup(p => p.GetInvoicePaymentStatusAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InvoicePaymentStatus.Paid);

        var services = new ServiceCollection();
        services.AddScoped(_ => paymentService.Object);
        using var provider = services.BuildServiceProvider();

        var published = new List<MerchelloAutomateInvoicePaidNotification>();
        var eventAggregator = new Mock<IEventAggregator>();
        eventAggregator
            .Setup(e => e.PublishAsync(It.IsAny<MerchelloAutomateInvoicePaidNotification>(), It.IsAny<CancellationToken>()))
            .Callback<MerchelloAutomateInvoicePaidNotification, CancellationToken>((n, _) => published.Add(n))
            .Returns(Task.CompletedTask);

        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });

        var handler = new MerchelloAutomateNotificationBridgeHandler(
            eventAggregator.Object,
            provider.GetRequiredService<IServiceScopeFactory>(),
            options.Object,
            NullLogger<MerchelloAutomateNotificationBridgeHandler>.Instance);

        // Refund payment -> ignored
        await handler.HandleAsync(new PaymentCreatedNotification(new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoiceId,
            PaymentSuccess = true,
            PaymentType = PaymentType.Refund,
            Amount = -50m
        }), CancellationToken.None);
        published.ShouldBeEmpty();

        // Failed payment -> ignored
        await handler.HandleAsync(new PaymentCreatedNotification(new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoiceId,
            PaymentSuccess = false,
            PaymentType = PaymentType.Payment,
            Amount = 50m
        }), CancellationToken.None);
        published.ShouldBeEmpty();

        // Successful payment with Paid status -> bridged
        await handler.HandleAsync(new PaymentCreatedNotification(new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoiceId,
            PaymentSuccess = true,
            PaymentType = PaymentType.Payment,
            PaymentProviderAlias = "stripe",
            Amount = 100m,
            CurrencyCode = "GBP"
        }), CancellationToken.None);
        published.Count.ShouldBe(1);

        // Captured payment with Paid status -> bridged
        await handler.HandleAsync(new PaymentCapturedNotification(new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoiceId,
            PaymentSuccess = true,
            PaymentType = PaymentType.Payment,
            PaymentProviderAlias = "stripe",
            Amount = 100m,
            CurrencyCode = "GBP"
        }, 100m), CancellationToken.None);
        published.Count.ShouldBe(2);

        // Partially paid -> ignored
        paymentService.Setup(p => p.GetInvoicePaymentStatusAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InvoicePaymentStatus.PartiallyPaid);
        await handler.HandleAsync(new PaymentCreatedNotification(new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoiceId,
            PaymentSuccess = true,
            PaymentType = PaymentType.Payment,
            Amount = 50m
        }), CancellationToken.None);
        published.Count.ShouldBe(2);

        // Paid by an edit -> bridged, unless it was paid before
        paymentService.Setup(p => p.GetInvoicePaymentStatusAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(InvoicePaymentStatus.Paid);
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoiceId,
            PaymentSuccess = true,
            PaymentType = PaymentType.Payment,
            Amount = 50m,
            CurrencyCode = "GBP"
        };
        var paidInvoice = new Invoice { Id = invoiceId };
        await handler.HandleAsync(new InvoicePaidByEditNotification(paidInvoice, payment) { WasPaidBefore = true }, CancellationToken.None);
        published.Count.ShouldBe(2);
        await handler.HandleAsync(new InvoicePaidByEditNotification(paidInvoice, payment), CancellationToken.None);
        published.Count.ShouldBe(3);
    }

    [Fact]
    public async Task BridgeHandler_ShortCircuitsWhenNoSubscribers_AndSwallowsEventAggregatorExceptions()
    {
        var registry = new Mock<ITriggerSubscriptionRegistry>();
        registry.Setup(r => r.HasSubscribersAsync(MerchelloAutomateConstants.TriggerAliases.OrderCreated, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var eventAggregator = new Mock<IEventAggregator>();
        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });
        using var provider = new ServiceCollection().BuildServiceProvider();

        var handler = new MerchelloAutomateNotificationBridgeHandler(
            eventAggregator.Object,
            provider.GetRequiredService<IServiceScopeFactory>(),
            options.Object,
            NullLogger<MerchelloAutomateNotificationBridgeHandler>.Instance,
            triggerSubscriptionRegistry: registry.Object);

        await handler.HandleAsync(new OrderCreatedNotification(new Order { Id = Guid.NewGuid() }), CancellationToken.None);
        eventAggregator.Verify(
            e => e.PublishAsync(It.IsAny<MerchelloAutomateOrderCreatedNotification>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // Now enable subscriber and throw from eventAggregator -> must not propagate!
        registry.Setup(r => r.HasSubscribersAsync(MerchelloAutomateConstants.TriggerAliases.OrderCreated, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        eventAggregator
            .Setup(e => e.PublishAsync(It.IsAny<MerchelloAutomateOrderCreatedNotification>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated Automate failure"));

        await Should.NotThrowAsync(() =>
            handler.HandleAsync(new OrderCreatedNotification(new Order { Id = Guid.NewGuid() }), CancellationToken.None));
    }

    [Fact]
    public async Task BridgeHandler_SuppressesEventsInsideRecursionContext()
    {
        var eventAggregator = new Mock<IEventAggregator>();
        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });
        using var provider = new ServiceCollection().BuildServiceProvider();

        var handler = new MerchelloAutomateNotificationBridgeHandler(
            eventAggregator.Object,
            provider.GetRequiredService<IServiceScopeFactory>(),
            options.Object,
            NullLogger<MerchelloAutomateNotificationBridgeHandler>.Instance);

        using (MerchelloAutomateRecursionContext.Suppress())
        {
            await handler.HandleAsync(new OrderCreatedNotification(new Order { Id = Guid.NewGuid() }), CancellationToken.None);
        }

        eventAggregator.Verify(
            e => e.PublishAsync(It.IsAny<MerchelloAutomateOrderCreatedNotification>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
