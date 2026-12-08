---
description: Understand Merchello's priority-ordered notification pipeline, cancelable before-events, and fault-isolated event handling.
---

# Notification and Event System

Merchello publishes domain events via Umbraco's notification pipeline wrapped by [`IMerchelloNotificationPublisher`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Notifications/MerchelloNotificationPublisher.cs), adding priority-ordered execution, shared per-event state, and graceful handler fault isolation. Built-in [Email](../email/email-overview.md) and [Webhook](../webhooks/webhooks-overview.md) integrations are themselves notification handlers.

## Base Classes

All Merchello notifications inherit one of three base classes in [`Merchello.Core/Notifications/Base`](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Core/Notifications/Base):

| Base Class | Purpose | Cancelable | Carries `Entity` |
| --- | --- | --- | --- |
| `MerchelloNotification` | Post-event ("after") observation; exposes `IDictionary<string, object?> State` | No | No |
| `MerchelloCancelableNotification<TEntity>` | Pre-event ("before") validation or entity mutation; `Cancel`, `CancelReason`, `CancelOperation(reason)` | Yes | Yes (`Entity`) |
| `MerchelloSimpleCancelableNotification` | Pre-event ("before") cancellation without a single modifiable entity (e.g., stock ops) | Yes | No |

## Subscribing & Canceling

Implement `INotificationAsyncHandler<T>` and register it in startup:

```csharp
[NotificationHandlerPriority(2000)]
public class SyncOrderToErpHandler(ILogger<SyncOrderToErpHandler> logger)
    : INotificationAsyncHandler<OrderCreatedNotification>
{
    public async Task HandleAsync(OrderCreatedNotification notification, CancellationToken ct)
    {
        try
        {
            // Sync notification.Order to external ERP
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "ERP sync failed for order {OrderId}", notification.Order.Id);
        }
    }
}

// In Program.cs / Composer:
builder.AddNotificationAsyncHandler<OrderCreatedNotification, SyncOrderToErpHandler>();
```

To block a "before" operation, call `CancelOperation(reason)` (publishing short-circuits as soon as `notification.Cancel` is `true`):

```csharp
[NotificationHandlerPriority(100)]
public class ValidateInvoiceHandler : INotificationAsyncHandler<InvoiceSavingNotification>
{
    public Task HandleAsync(InvoiceSavingNotification notification, CancellationToken ct)
    {
        if (notification.Entity.Total <= 0)
        {
            notification.CancelOperation("Invoice total must be greater than zero");
        }
        return Task.CompletedTask;
    }
}
```

## Handler Priorities

[`[NotificationHandlerPriority(int)]`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Notifications/NotificationHandlerPriorityAttribute.cs) controls execution order. **Lower numbers run first**; omitted attributes default to **`1000`**.

### Priority Ranges

| Range | Purpose | Examples |
| ---: | --- | --- |
| `100–500` | Validation | Business-rule checks, cancel invalid operations |
| `1000` | Business logic | Default priority, core processing, startup handlers |
| `1500–1900` | Post-processing | Digital downloads (`1500`), abandoned checkout conversion (`1500`), 3PL submission/cancel (`1800`), auto-shipment (`1900`), post-purchase upsells (`1900`) |
| `2000` | Audit & timeline | `InvoiceTimelineHandler`, `FulfilmentTimelineHandler` |
| `2050` | Email enrichment | `UpsellEmailEnrichmentHandler` (runs right before email dispatch) |
| `2100` | Email | `EmailNotificationHandler` |
| `2200` | Webhooks & analytics | `WebhookNotificationHandler`, `UpsellConversionHandler` |
| `2250` | Umbraco Automate bridge | `MerchelloAutomateNotificationBridgeHandler` *(optional [`Umbraco.Community.Merchello.Automate`](../automation/index.md) package)* |
| `2300` | Auto-add upsells | `AutoAddUpsellHandler`, `AutoAddRemovalTracker` |
| `3000` | Commerce protocols | `UcpOrderWebhookHandler` |

!!! note "Build-time analyzer enforcement"
    [`NotificationHandlerPriorityRangeAnalyzer`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.ArchitectureAnalyzers/Analyzers/NotificationHandlerPriorityRangeAnalyzer.cs) (`MERCH020`) checks handlers whose class name matches a standard category (`Digital` -> `1500`, `Fulfilment` -> `1800–1900`, `Timeline`/`Audit` -> `2000`, `Email` -> `2100`, `Webhook` -> `2200`, `Ucp`/`Protocol` -> `3000`).

## The `State` Dictionary

Every `MerchelloNotification` carries a `State` dictionary so earlier-priority handlers can pass data to later-priority handlers processing the **same notification instance** (for example, `UpsellEmailEnrichmentHandler` at `2050` populates `notification.State["UpsellSuggestions"]` on `OrderCreatedNotification` before `EmailNotificationHandler` runs at `2100`):

```csharp
[NotificationHandlerPriority(2050)]
public class EnrichOrderHandler : INotificationAsyncHandler<OrderCreatedNotification>
{
    public Task HandleAsync(OrderCreatedNotification notification, CancellationToken ct)
    {
        notification.State["CustomPromoCode"] = "WELCOME10";
        return Task.CompletedTask;
    }
}

[NotificationHandlerPriority(2150)]
public class ConsumeEnrichedOrderHandler : INotificationAsyncHandler<OrderCreatedNotification>
{
    public Task HandleAsync(OrderCreatedNotification notification, CancellationToken ct)
    {
        if (notification.State.TryGetValue("CustomPromoCode", out var code))
        {
            // Use (string?)code
        }
        return Task.CompletedTask;
    }
}
```

## Fault Tolerance

Side-effect handlers must always catch and log exceptions without rethrowing. While `MerchelloNotificationPublisher` catches unhandled exceptions per handler to keep remaining handlers running, the `MERCH017` Roslyn analyzer flags handlers that omit `try`/`catch`. Follow the pattern in [`EmailNotificationHandler.ProcessEmailsAsync`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/Handlers/EmailNotificationHandler.cs#L194).

## Available Notifications (168 Domain Classes)

Standard 6-event CRUD uses `Creating*`/`Created`, `Saving*`/`Saved`, `Deleting*`/`Deleted` (`*` = cancelable):

| Domain | Notifications |
| --- | --- |
| **Full CRUD (6)** | `Product`, `Customer` (+`CustomerPasswordResetRequested`, `CustomersMerging*`/`CustomersMerged`, `CustomerDataExporting*`/`CustomerDataExported`, `CustomerErasing*`/`CustomerErased`), `CustomerSegment`, `Discount` (+`StatusChanging*`/`Changed`), `UpsellRule` (+`StatusChanging*`/`Changed`), `Supplier`, `Warehouse`, `TaxGroup`, `ShippingTaxOverride`, `ShippingOption` |
| **Invoices & Orders** | `Invoice` (`Saving*`/`Saved`, `Deleting*`/`Deleted`, `Cancelling*`/`Cancelled`, `Reminder`, `Overdue`, `InvoiceAggregateChanged`), `Order` (`Creating*`/`Created`, `Saving*`/`Saved`, `StatusChanging*`/`Changed`), `OrderGroupingModifying*`/`OrderGrouping` |
| **Payments & Shipments** | `Payment` (`Creating*`/`Created`, `Capturing*`/`Captured`, `Voiding*`/`Voided`, `Refunding*`/`Refunded`, `Failed`, `DisputeOpened`, `DisputeResolved`), `SavedPaymentMethod` (`Creating*`/`Created`, `Deleting*`/`Deleted`), `Shipment` (`Creating*`/`Created`, `Saving*`/`Saved`, `StatusChanging*`/`Changed`) |
| **Basket & Checkout** | `BasketCreated`, `BasketClearing*`/`Cleared`, `BasketItemAdding*`/`Added`, `BasketItemRemoving*`/`Removed`, `BasketItemQuantityChanging*`/`Changed`, `BasketCurrencyChanging*`/`Changed`, `CheckoutAddressesChanging*`/`Changed`, `ShippingSelectionChanging*`/`Changed`, `DiscountCodeApplying*`/`Applied`/`Removed`, `StockValidationFailedAtCheckout` |
| **Abandoned Checkout** | `CheckoutAbandoned`, `CheckoutAbandonedFirst`, `CheckoutAbandonedReminder`, `CheckoutAbandonedFinal`, `CheckoutRecovered`, `CheckoutRecoveryConverted` |
| **Inventory** | `StockReserving*`/`Reserved`, `StockReleasing*`/`Released`, `StockAllocating*`/`Allocated`, `StockAdjusted`, `LowStock` |
| **Fulfilment, Digital & FX** | `FulfilmentSubmitting*`/`Submitted`, `FulfilmentSubmissionAttemptFailed`, `FulfilmentSubmissionFailed`, `FulfilmentInventoryUpdated`, `FulfilmentProductSynced`, `SupplierOrder`, `DigitalProductDelivered`, `ExchangeRatesRefreshed`, `ExchangeRateFetchFailed` |
| **Protocols (UCP) & Cache** | `AgentAuthenticating*`/`Authenticated`, `ProtocolCartCreating*`/`Created`/`Updating*`/`Updated`/`Canceled`, `ProtocolSessionCreating*`/`Created`/`Updating*`/`Updated`/`Completing*`/`Completed`, `ProtocolWebhookSending*`/`Sent`, `MerchelloCacheRefresherNotification` |

Browse all discovered notifications (including custom `MerchelloNotification` subclasses defined in host and plugin assemblies) and registered handlers live in the backoffice under **Merchello > Notifications** (`GET /umbraco/api/v1/notifications`), complete with quick filters (`Cancelable`, `Unhandled`, `Shared priority`, `External assemblies`) and priority-number search.

## Built-In Handlers

| Handler | Priority | Responsibility |
| --- | ---: | --- |
| [`AbandonedCheckoutConversionHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Handlers/AbandonedCheckoutConversionHandler.cs) | `1500` | Completes abandoned checkout tracking on `PaymentCreatedNotification` and Purchase Order `InvoiceSavedNotification` (deletes never-abandoned rows, converts genuinely abandoned carts) |
| [`DigitalProductPaymentHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/DigitalProducts/Handlers/DigitalProductPaymentHandler.cs) | `1500` | Creates download links and auto-completes digital-only orders |
| [`PaymentDisputeOrderHoldHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Handlers/PaymentDisputeOrderHoldHandler.cs) | `1600` | Automatically places unshipped orders `OnHold` on `PaymentDisputeOpenedNotification` |
| [`FulfilmentOrderSubmissionHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Handlers/FulfilmentOrderSubmissionHandler.cs) | `1800` | Submits paid orders to 3PL providers (Supplier Direct respects trigger policy) |
| [`FulfilmentCancellationHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Handlers/FulfilmentCancellationHandler.cs) | `1800` | Cancels orders at 3PL on cancellation status change |
| [`FulfilmentAutoShipmentHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Handlers/FulfilmentAutoShipmentHandler.cs) | `1900` | Creates preparing shipment after internal/Supplier Direct submission |
| [`PaymentPostPurchaseHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Upsells/Services/PaymentPostPurchaseHandler.cs) | `1900` | Opens post-purchase upsell window after payment |
| [`InvoiceTimelineHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Notifications/Handlers/InvoiceTimelineHandler.cs) | `2000` | Logs order/shipment/payment events to invoice timeline |
| [`FulfilmentTimelineHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Fulfilment/Handlers/FulfilmentTimelineHandler.cs) | `2000` | Logs fulfilment submission/failure events to timeline |
| [`UpsellEmailEnrichmentHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Upsells/Services/UpsellEmailEnrichmentHandler.cs) | `2050` | Attaches upsell recommendations to `OrderCreatedNotification.State` |
| [`EmailNotificationHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Email/Handlers/EmailNotificationHandler.cs) | `2100` | Queues and attempts bounded inline dispatch for email deliveries (26 notifications across 30 topics) |
| [`WebhookNotificationHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Webhooks/Handlers/WebhookNotificationHandler.cs) | `2200` | Queues outbound webhooks (42 notifications across 39 topics) |
| [`UpsellConversionHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Upsells/Services/UpsellConversionHandler.cs) | `2200` | Attributes upsell conversions on `OrderCreatedNotification` |
| [`AutoAddUpsellHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Upsells/Services/AutoAddUpsellHandler.cs) | `2300` | Auto-adds configured upsell items on `BasketItemAddedNotification` |
| [`AutoAddRemovalTracker`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Upsells/Services/AutoAddRemovalTracker.cs) | `2300` | Prevents re-adding shopper-removed auto-add upsells |
| [`UcpOrderWebhookHandler`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/UCP/Handlers/UcpOrderWebhookHandler.cs) | `3000` | Sends ES256-signed UCP order/shipment webhooks to agents |

## Related Topics

- [Writing Custom Notification Handlers](../extending/notification-handlers.md)
- [Email System](../email/email-overview.md)
- [Outbound Webhooks](../webhooks/webhooks-overview.md)
- [Fulfilment System](../fulfilment/fulfilment-overview.md)
- [UCP Protocol](../ucp/ucp-overview.md)
- [Internal Events, Jobs & Caching Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/events-jobs-caching.md)
