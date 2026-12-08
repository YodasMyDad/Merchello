---
description: Write and register custom Merchello notification handlers with INotificationAsyncHandler, handler priorities, cancelable short-circuiting rules, and lifecycle sequences.
---

# Custom Notification Handlers

Merchello publishes Umbraco notifications across entity lifecycles (products, orders, payments, shipments, baskets, checkout, inventory, fulfilment, and protocols) via `IMerchelloNotificationPublisher`, which executes handlers in `[NotificationHandlerPriority]` order.

## Notification Handlers vs Outbound Webhooks

Choose the right tool before writing a handler:

| Need | Use **Notification Handler** (C#) | Use **[Outbound Webhook](../webhooks/webhooks-overview.md)** (HTTP) |
| --- | --- | --- |
| Validate or block an operation before save (`CancelOperation`) | **Yes** (`*Creating`/`*Saving`/`*Changing`) | No (post-event only) |
| Mutate an entity or enrich `notification.State` before downstream handlers | **Yes** | No |
| Query/update local Merchello or Umbraco DB in-process | **Yes** | No |
| Push events to an external ERP, CRM, Slack, or microservice | Avoid if slow/unreliable | **Yes**: database queue, retries, backoff, HMAC signing, delivery logs |
| Must never slow down checkout or payment confirmation | Requires fast local work | **Yes**: dispatched asynchronously by `OutboundDeliveryJob` |

## Base Notification Types

| Base Class | When Published | Cancelable? | Payload |
| --- | --- | --- | --- |
| `MerchelloCancelableNotification<T>` | Before an operation (`*Creating`, `*Saving`, `*Deleting`, `*Changing`) | Yes (`CancelOperation(reason)`) | `Entity` (plus typed alias such as `Order`, `Product`, `Invoice`) + `State` |
| `MerchelloSimpleCancelableNotification` | Before an operation without a single entity (e.g., stock ops) | Yes (`CancelOperation(reason)`) | Operation-specific properties + `State` |
| `MerchelloNotification` | After an operation completes (`*Created`, `*Saved`, `*Deleted`, `*Changed`) | No (read-only) | Typed domain properties (e.g., `Order`, `Product`, `Payment`) + `State` |

!!! note "Payload property names"
    Read-only "After" notifications inherit `MerchelloNotification` and expose typed properties (`notification.Order`, `notification.Product`, `notification.Payment`) rather than `notification.Entity`. Product notifications (`ProductCreating`/`Saving`/`Saved`) wrap `ProductRoot` (variants are on `ProductRoot.Products`).

## Basic Side-Effect Handler

Implement `INotificationAsyncHandler<TNotification>`, add `[NotificationHandlerPriority]`, and catch/log exceptions locally:

```csharp
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Order;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

[NotificationHandlerPriority(2000)]
public class OrderCreatedAuditHandler(
    ILogger<OrderCreatedAuditHandler> logger)
    : INotificationAsyncHandler<OrderCreatedNotification>
{
    public async Task HandleAsync(
        OrderCreatedNotification notification,
        CancellationToken cancellationToken)
    {
        try
        {
            logger.LogInformation("Recording custom audit for order {OrderId}", notification.Order.Id);
            await RecordLocalAuditAsync(notification.Order, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to record audit for order {OrderId}", notification.Order.Id);
        }
    }
}
```

## Registration

Unlike providers, notification handlers are **not** auto-discovered by [Extension Manager](extension-manager.md). Register them explicitly via an Umbraco `IComposer` or in `Program.cs` (see [`MerchelloBuilderExtensions.Notifications.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/DependencyInjection/MerchelloBuilderExtensions.Notifications.cs) for all built-in registrations):

```csharp
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.DependencyInjection;

public class MyNotificationComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.AddNotificationAsyncHandler<OrderCreatedNotification, OrderCreatedAuditHandler>();
        builder.AddNotificationAsyncHandler<PaymentCreatedNotification, PaymentCreatedSyncHandler>();
    }
}
```

!!! warning "Constructor injection & DI scope"
    Use **constructor injection only**. `MerchelloNotificationPublisher` creates a fresh `IServiceScope` per publish and resolves registered handlers from it, so `Scoped` services are safe to inject.

## Critical Rules & Common Mistakes

!!! warning "Must Implement `INotificationAsyncHandler<T>` (Not `INotificationHandler<T>`)"
    `MerchelloNotificationPublisher` resolves **only** `INotificationAsyncHandler<TNotification>` from DI. A synchronous `INotificationHandler<TNotification>` registered via `AddNotificationHandler<...>()` will compile and register without error, **but will be silently ignored** for all Merchello notifications!

- **`PublishCancelableAsync` short-circuits on the first cancellation:** As soon as a handler calls `notification.CancelOperation("reason")`, `MerchelloNotificationPublisher` logs the cancellation and returns `true` immediately. Higher-priority (larger number) handlers for that notification will **not** run. Place validation handlers at priorities `100–500` so they reject invalid operations before enrichment handlers run.
- **Don't block checkout with slow external HTTP calls:** Notification handlers run synchronously within the publishing request (basket updates, checkout submit, payment confirmation). For external ERP/CRM webhooks that can time out or fail, use [Outbound Webhooks](../webhooks/webhooks-overview.md) or write to a lightweight queue processed by a [Background Job](../background-jobs/background-jobs.md).
- **Guard against infinite recursion in `*Saved` handlers:** Calling `IProductService.Update*()` inside a `ProductSavedNotification` handler (or saving an order inside `OrderSavedNotification`) re-publishes the same notification. Always check whether a change is actually needed or guard with an explicit condition before re-saving.
- **Never rethrow in side-effect handlers:** Catch and log locally so a secondary integration can never fail a customer payment or order save.
- **Respect EF Core scope rules:** Never call `db.Database.BeginTransactionAsync()` inside `EFCoreScope.ExecuteWithContextAsync()`, and never parallelize database/service calls with `Task.WhenAll`; see [Umbraco EF Core Notes](../advanced/umbraco-ef-core.md).

## Handler Priorities

`[NotificationHandlerPriority(N)]` controls execution order: **lower values run first** (default: `1000`).

| Priority | Stage | Built-in Examples |
| ---: | --- | --- |
| 100–500 | Validation / pre-mutation | Custom validation and enrichment handlers |
| 1000 | Core business logic | Default when attribute is omitted |
| 1500–1900 | Post-processing | `DigitalProductPaymentHandler` (1500), `AbandonedCheckoutConversionHandler` (1500), `FulfilmentOrderSubmissionHandler` (1800), `FulfilmentAutoShipmentHandler` (1900), `PaymentPostPurchaseHandler` (1900) |
| 2000 | Audit / timeline | `InvoiceTimelineHandler`, `FulfilmentTimelineHandler` |
| 2050 | Email enrichment | `UpsellEmailEnrichmentHandler` |
| 2100 | Email dispatch | `EmailNotificationHandler` |
| 2200 | Webhooks & analytics | `WebhookNotificationHandler`, `UpsellConversionHandler` |
| 2300 | Auto-add upsells | `AutoAddUpsellHandler`, `AutoAddRemovalTracker` |
| 3000 | Commerce protocols | `UcpOrderWebhookHandler` |

## Key Ecommerce Lifecycle Sequences

Knowing which notifications fire, and in what order, makes it easy to pick the right hook:

- **Checkout:** `CheckoutAddressesChanging` → `CheckoutAddressesChanged` → `OrderGroupingModifying` → `OrderGrouping` → `ShippingSelectionChanging` → `ShippingSelectionChanged` → `DiscountCodeApplying` → `DiscountCodeApplied` → `InvoiceSaving` → `OrderCreating`
- **Payment Confirmation:** `PaymentCreating` → `PaymentCreated` (triggers `DigitalProductPaymentHandler` [1500], `AbandonedCheckoutConversionHandler` [1500], `FulfilmentOrderSubmissionHandler` [1800], `PaymentPostPurchaseHandler` [1900], `InvoiceTimelineHandler` [2000], `UpsellEmailEnrichmentHandler` [2050], `EmailNotificationHandler` [2100], `WebhookNotificationHandler` [2200]) → deferred `InvoiceSaved` & `OrderCreated`
- **Fulfilment & Shipping:** `FulfilmentSubmitting` → `FulfilmentSubmitted` (triggers `FulfilmentAutoShipmentHandler` [1900] if enabled, `FulfilmentTimelineHandler` [2000], `WebhookNotificationHandler` [2200]) → `ShipmentCreating` → `ShipmentCreated` → `ShipmentStatusChanging` → `ShipmentStatusChanged` → `OrderStatusChanging` → `OrderStatusChanged`
- **Refund & Cancellation:** `PaymentRefunding` → `PaymentRefunded` (timeline [2000], email [2100], webhook [2200], UCP [3000]) · `InvoiceCancelling` → `InvoiceCancelled` (releases stock, cancels payment links, sends cancellation email/webhook)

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

!!! note "State lifetime"
    `State` is scoped to a single notification instance. It is **not** automatically copied from a "Before" (`*Saving`) notification to its "After" (`*Saved`) notification.

## Available Notifications

Common notifications (`*ing` / `Modifying` variants are cancelable; `*ed` / `Canceled` / observation variants are read-only; see [Notification System](../notifications/notification-system.md) for the full catalog):

| Domain | Notifications |
| --- | --- |
| Products | `ProductCreating`/`Created`, `ProductSaving`/`Saved`, `ProductDeleting`/`Deleted` |
| Orders | `OrderCreating`/`Created`, `OrderSaving`/`Saved`, `OrderStatusChanging`/`Changed` |
| Invoices | `InvoiceSaving`/`Saved`, `InvoiceDeleting`/`Deleted`, `InvoiceCancelling`/`Cancelled`, `InvoiceReminder`, `InvoiceOverdue`, `InvoiceAggregateChangedNotification` |
| Payments | `PaymentCreating`/`Created`, `PaymentCapturing`/`Captured`, `PaymentVoiding`/`Voided`, `PaymentRefunding`/`Refunded`, `PaymentFailed`, `PaymentDisputeOpened`/`Resolved`, `SavedPaymentMethodCreating`/`Created`/`Deleting`/`Deleted` |
| Shipments | `ShipmentCreating`/`Created`, `ShipmentSaving`/`Saved`, `ShipmentStatusChanging`/`Changed` |
| Basket | `BasketCreated`, `BasketClearing`/`Cleared`, `BasketItemAdding`/`Added`, `BasketItemRemoving`/`Removed`, `BasketItemQuantityChanging`/`Changed`, `BasketCurrencyChanging`/`Changed` |
| Checkout | `CheckoutAddressesChanging`/`Changed`, `DiscountCodeApplying`/`Applied`/`Removed`, `ShippingSelectionChanging`/`Changed`, `StockValidationFailedAtCheckout`, `CheckoutAbandoned*`, `CheckoutRecovered`, `CheckoutRecoveryConverted` |
| Order Grouping | `OrderGroupingModifyingNotification` (cancelable), `OrderGroupingNotification` |
| Customers | `CustomerCreating`/`Created`, `CustomerSaving`/`Saved`, `CustomerDeleting`/`Deleted`, `CustomerPasswordResetRequested`, `CustomerSegment*` |
| Inventory | `StockReserving`/`Reserved`, `StockReleasing`/`Released`, `StockAllocating`/`Allocated`, `StockAdjusted`, `LowStock` |
| Discounts & Upsells | `Discount*` (+ `StatusChanging`/`Changed`), `UpsellRule*` (+ `StatusChanging`/`Changed`) |
| Fulfilment, Digital & Rates | `FulfilmentSubmitting`/`Submitted`/`SubmissionAttemptFailed`/`SubmissionFailed`/`InventoryUpdated`/`ProductSynced`, `SupplierOrder`, `DigitalProductDelivered`, `ExchangeRatesRefreshed`, `ExchangeRateFetchFailed` |
| Protocols | `AgentAuthenticating`/`Authenticated`, `ProtocolSession*`, `ProtocolCart*`, `ProtocolWebhookSending`/`Sent` |

## Reference

- Base classes & attribute: [NotificationHandlerPriorityAttribute.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Notifications/NotificationHandlerPriorityAttribute.cs), [MerchelloNotification.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Notifications/Base/MerchelloNotification.cs), [MerchelloCancelableNotification.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Notifications/Base/MerchelloCancelableNotification.cs), [MerchelloSimpleCancelableNotification.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Notifications/Base/MerchelloSimpleCancelableNotification.cs)
- Built-in registrations & examples: [MerchelloBuilderExtensions.Notifications.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/DependencyInjection/MerchelloBuilderExtensions.Notifications.cs) (e.g., `InvoiceTimelineHandler`, `WebhookNotificationHandler`) and `Merchello.ActionExamples`

## Related Guides

- [Notification System Catalog](../notifications/notification-system.md)
- [Outbound Webhooks](../webhooks/webhooks-overview.md)
- [Umbraco EF Core Notes](../advanced/umbraco-ef-core.md)
- [Extension Manager](extension-manager.md)
