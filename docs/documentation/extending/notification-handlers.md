# Custom Notification Handlers

Merchello publishes Umbraco notifications across entity lifecycles (products, orders, payments, shipments, baskets, checkout, inventory, fulfilment, and protocols) via `IMerchelloNotificationPublisher`, which executes handlers in `[NotificationHandlerPriority]` order.

## Base Notification Types

| Base Class | When Published | Cancelable? | Payload |
|---|---|---|---|
| `MerchelloCancelableNotification<T>` | Before an operation (`*Creating`, `*Saving`, `*Deleting`, `*Changing`) | Yes (`CancelOperation(reason)`) | `Entity` (plus typed alias such as `Order`, `Product`, `Invoice`) + `State` |
| `MerchelloSimpleCancelableNotification` | Before an operation without a single entity (e.g., stock ops) | Yes (`CancelOperation(reason)`) | Operation-specific properties + `State` |
| `MerchelloNotification` | After an operation completes (`*Created`, `*Saved`, `*Deleted`, `*Changed`) | No (read-only) | Typed domain properties (e.g., `Order`, `Product`, `Payment`) + `State` |

> **Note:** Read-only "After" notifications inherit `MerchelloNotification` and expose typed properties (`notification.Order`, `notification.Product`, `notification.Payment`) rather than `notification.Entity`. Product notifications (`ProductCreating`/`Saving`/`Saved`) wrap `ProductRoot` (variants are on `ProductRoot.Products`).

## Basic Side-Effect Handler

Implement `INotificationAsyncHandler<TNotification>`, add `[NotificationHandlerPriority]`, and catch/log exceptions locally:

```csharp
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Order;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

[NotificationHandlerPriority(2000)]
public class OrderCreatedSyncHandler(
    ILogger<OrderCreatedSyncHandler> logger)
    : INotificationAsyncHandler<OrderCreatedNotification>
{
    public async Task HandleAsync(
        OrderCreatedNotification notification,
        CancellationToken cancellationToken)
    {
        try
        {
            logger.LogInformation("Syncing order {OrderId} to ERP", notification.Order.Id);
            await SyncToErpAsync(notification.Order, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to sync order {OrderId} to ERP", notification.Order.Id);
        }
    }
}
```

## Registration

Unlike providers, notification handlers are **not** auto-discovered. Register them explicitly via an Umbraco `IComposer` or in `Program.cs`/`Startup.cs` (see [`Startup.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Startup.cs) for built-in registrations):

```csharp
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.DependencyInjection;

public class MyNotificationComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.AddNotificationAsyncHandler<OrderCreatedNotification, OrderCreatedSyncHandler>();
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, PaymentCreatedSyncHandler>();
    }
}
```

> **Warning:** Use **constructor injection only**. `MerchelloNotificationPublisher` creates a fresh DI scope per publish and resolves registered handlers from it, so `Scoped` services are safe to inject.

## Handler Priorities

`[NotificationHandlerPriority(N)]` controls execution order — **lower values run first** (default: `1000`).

| Priority | Stage | Built-in Examples |
|---:|---|---|
| 100–500 | Validation / pre-mutation | Custom validation and enrichment handlers |
| 1000 | Core business logic | Default when attribute is omitted |
| 1500–1900 | Post-processing | `DigitalProductPaymentHandler` (1500), `AbandonedCheckoutConversionHandler` (1500), `FulfilmentOrderSubmissionHandler` (1800), `FulfilmentAutoShipmentHandler` (1900), `PaymentPostPurchaseHandler` (1900) |
| 2000 | Audit / timeline | `InvoiceTimelineHandler`, `FulfilmentTimelineHandler` |
| 2050 | Email enrichment | `UpsellEmailEnrichmentHandler` |
| 2100 | Email dispatch | `EmailNotificationHandler` |
| 2200 | Webhooks & analytics | `WebhookNotificationHandler`, `UpsellConversionHandler` |
| 2300 | Auto-add upsells | `AutoAddUpsellHandler`, `AutoAddRemovalTracker` |
| 3000 | Commerce protocols | `UcpOrderWebhookHandler` |

## Canceling & Modifying "Before" Operations

"Before" handlers can reject an operation via `CancelOperation(reason)` or mutate the entity before persistence:

```csharp
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Product;
using Umbraco.Cms.Core.Events;

[NotificationHandlerPriority(100)]
public class ValidateProductHandler : INotificationAsyncHandler<ProductCreatingNotification>
{
    public Task HandleAsync(ProductCreatingNotification notification, CancellationToken ct)
    {
        if (notification.Product.Products.Any(v => v.Price < 0))
            notification.CancelOperation("Variant price cannot be negative.");

        return Task.CompletedTask;
    }
}

[NotificationHandlerPriority(500)]
public class EnrichProductHandler : INotificationAsyncHandler<ProductSavingNotification>
{
    public Task HandleAsync(ProductSavingNotification notification, CancellationToken ct)
    {
        foreach (var variant in notification.Product.Products)
        {
            if (string.IsNullOrWhiteSpace(variant.Sku))
                variant.Sku = $"PROD-{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        }

        return Task.CompletedTask;
    }
}
```

## Sharing State Between Handlers

Every notification carries `IDictionary<string, object?> State` to pass data between handlers of the **same notification** running at different priorities (the same pattern `UpsellEmailEnrichmentHandler` at `2050` uses to pass `UpsellSuggestions` to `EmailNotificationHandler` at `2100` on `OrderCreatedNotification`):

```csharp
[NotificationHandlerPriority(2050)]
public class AttachOrderMetadataHandler : INotificationAsyncHandler<OrderCreatedNotification>
{
    public Task HandleAsync(OrderCreatedNotification notification, CancellationToken ct)
    {
        notification.State["erpRegion"] = "EU";
        return Task.CompletedTask;
    }
}

[NotificationHandlerPriority(2150)]
public class ConsumeOrderMetadataHandler : INotificationAsyncHandler<OrderCreatedNotification>
{
    public Task HandleAsync(OrderCreatedNotification notification, CancellationToken ct)
    {
        if (notification.State.TryGetValue("erpRegion", out var region))
        {
            // Use region prepared by the earlier handler
        }

        return Task.CompletedTask;
    }
}
```

> **Note:** `State` is scoped to a single notification instance — it is **not** automatically copied from a "Before" (`*Saving`) notification to its "After" (`*Saved`) notification.

## Available Notifications

Common notifications (`*ing` / `Modifying` variants are cancelable; `*ed` / `Canceled` / observation variants are read-only; see [Notification System](../notifications/notification-system.md) for the full catalog):

| Domain | Notifications |
|---|---|
| Products | `ProductCreating`/`Created`, `ProductSaving`/`Saved`, `ProductDeleting`/`Deleted` |
| Orders | `OrderCreating`/`Created`, `OrderSaving`/`Saved`, `OrderStatusChanging`/`Changed` |
| Invoices | `InvoiceSaving`/`Saved`, `InvoiceDeleting`/`Deleted`, `InvoiceCancelling`/`Cancelled`, `InvoiceReminder`, `InvoiceOverdue`, `InvoiceAggregateChangedNotification` |
| Payments | `PaymentCreating`/`Created`, `PaymentRefunding`/`Refunded`, `SavedPaymentMethodCreating`/`Created`/`Deleting`/`Deleted` |
| Shipments | `ShipmentCreating`/`Created`, `ShipmentSaving`/`Saved`, `ShipmentStatusChanging`/`Changed` |
| Basket | `BasketCreated`, `BasketClearing`/`Cleared`, `BasketItemAdding`/`Added`, `BasketItemRemoving`/`Removed`, `BasketItemQuantityChanging`/`Changed`, `BasketCurrencyChanging`/`Changed` |
| Checkout | `CheckoutAddressesChanging`/`Changed`, `DiscountCodeApplying`/`Applied`/`Removed`, `ShippingSelectionChanging`/`Changed`, `StockValidationFailedAtCheckout`, `CheckoutAbandoned*`, `CheckoutRecovered`, `CheckoutRecoveryConverted` |
| Order Grouping | `OrderGroupingModifyingNotification` (cancelable), `OrderGroupingNotification` |
| Customers | `CustomerCreating`/`Created`, `CustomerSaving`/`Saved`, `CustomerDeleting`/`Deleted`, `CustomerPasswordResetRequested`, `CustomerSegment*` |
| Inventory | `StockReserving`/`Reserved`, `StockReleasing`/`Released`, `StockAllocating`/`Allocated`, `StockAdjusted`, `LowStock` |
| Discounts & Upsells | `Discount*` (+ `StatusChanging`/`Changed`), `UpsellRule*` (+ `StatusChanging`/`Changed`) |
| Fulfilment, Digital & Rates | `FulfilmentSubmitting`/`Submitted`/`SubmissionAttemptFailed`/`SubmissionFailed`/`InventoryUpdated`/`ProductSynced`, `SupplierOrder`, `DigitalProductDelivered`, `ExchangeRatesRefreshed`, `ExchangeRateFetchFailed` |
| Protocols | `AgentAuthenticating`/`Authenticated`, `ProtocolSession*`, `ProtocolCart*`, `ProtocolWebhookSending`/`Sent` |

## Fault Tolerance Rules

- **Catch and log inside side-effect handlers; never rethrow.** While `MerchelloNotificationPublisher` isolates each handler in a `try/catch` so remaining handlers still run, catching locally ensures domain-specific logging and keeps handlers safe if invoked through Umbraco's `IEventAggregator`.
- **Cancel rather than throw in validation handlers.** In "Before" notifications, call `notification.CancelOperation("reason")` to abort cleanly and surface the reason to callers.
- **Assume external dependencies can fail.** Guard HTTP, file, and external API calls with timeouts and exception handling.

## Reference

- Base classes & attribute: [NotificationHandlerPriorityAttribute.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Notifications/NotificationHandlerPriorityAttribute.cs), [MerchelloNotification.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Notifications/Base/MerchelloNotification.cs), [MerchelloCancelableNotification.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Notifications/Base/MerchelloCancelableNotification.cs), [MerchelloSimpleCancelableNotification.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Notifications/Base/MerchelloSimpleCancelableNotification.cs)
- Built-in registrations & examples: [Startup.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Startup.cs) (e.g., `InvoiceTimelineHandler`, `WebhookNotificationHandler`) and `Merchello.ActionExamples`
