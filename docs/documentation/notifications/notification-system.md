---
description: Merchello's priority-ordered notification pipeline, custom async and sync handler registration, cancelable before-events, shared state, lifecycle sequences, and full 221-notification catalog.
---

# Notification System & Handlers

Merchello publishes domain events via Umbraco's notification pipeline wrapped by [`IMerchelloNotificationPublisher`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Notifications/MerchelloNotificationPublisher.cs), adding `[NotificationHandlerPriority]` ordering, shared per-event `State`, cancelable short-circuiting, and fault isolation. Built-in [Email](../email/email-overview.md), [Webhook](../webhooks/webhooks-overview.md), search indexing, and [Automate](../automation/index.md) integrations are themselves notification handlers.

## Notification Handlers vs Outbound Webhooks

| Need | **Notification Handler** (C#) | **[Outbound Webhook](../webhooks/webhooks-overview.md)** (HTTP) |
| --- | --- | --- |
| Validate/block before save (`CancelOperation`) | **Yes** (`*Creating`/`*Saving`/`*Changing`) | No (post-event only) |
| Mutate entity or enrich `notification.State` | **Yes** | No |
| Query/update local Merchello or Umbraco DB in-process | **Yes** | No |
| Push events to ERP, CRM, Slack, or microservice | Avoid if slow/unreliable | **Yes**: DB queue, retries, backoff, HMAC, delivery logs |
| Never slow down checkout / payment confirmation | Fast local work only | **Yes**: async via `OutboundDeliveryJob` |

## Base Notification Types

All notifications inherit one of three base classes in [`Merchello.Core/Notifications/Base`](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Core/Notifications/Base):

| Base Class | When Published | Cancelable | Payload |
| --- | --- | --- | --- |
| `MerchelloCancelableNotification<TEntity>` | Before (`*Creating`, `*Saving`, `*Deleting`, `*Changing`) | Yes (`Cancel`, `CancelReason`, `CancelOperation(reason)`) | `Entity` (+ typed alias e.g. `Order`, `Product`, `Invoice`) + `State` |
| `MerchelloSimpleCancelableNotification` | Before (no single entity, e.g. stock ops) | Yes (`CancelOperation(reason)`) | Operation-specific properties + `State` |
| `MerchelloNotification` | After (`*Created`, `*Saved`, `*Deleted`, `*Changed`) | No (read-only) | Typed properties (`Order`, `Product`, `Payment`) + `State` |

!!! note "Payload names"
    "After" notifications expose typed properties (`notification.Order`, `notification.Product`, `notification.Payment`) rather than `Entity`. Product notifications wrap `ProductRoot` (variants are on `ProductRoot.Products`).

## Writing, Canceling, State Sharing & Registration

Implement `INotificationAsyncHandler<T>` (recommended for async/I/O work) or synchronous `INotificationHandler<T>`, decorate with `[NotificationHandlerPriority(N)]`, and catch/log locally. Notification handlers are **not** auto-discovered by [Extension Manager](../extending/extension-manager.md) — register explicitly via `IComposer` or `Program.cs` ([`MerchelloBuilderExtensions.Notifications.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/DependencyInjection/MerchelloBuilderExtensions.Notifications.cs)):

```csharp
// 1. Before-event validation (100-500) & mutation
[NotificationHandlerPriority(100)]
public class ValidateProductHandler : INotificationAsyncHandler<ProductCreatingNotification>
{
    public Task HandleAsync(ProductCreatingNotification n, CancellationToken ct)
    {
        if (n.Product.Products.Any(v => v.Price < 0)) n.CancelOperation("Variant price cannot be negative.");
        return Task.CompletedTask;
    }
}

// 2. Side-effect handler + State sharing (2050 producer -> 2150 consumer on SAME notification instance)
[NotificationHandlerPriority(2050)]
public class EnrichOrderHandler(ILogger<EnrichOrderHandler> logger) : INotificationAsyncHandler<OrderCreatedNotification>
{
    public Task HandleAsync(OrderCreatedNotification n, CancellationToken ct)
    {
        try { n.State["erpRegion"] = "EU"; }
        catch (Exception ex) { logger.LogError(ex, "Enrichment failed for {OrderId}", n.Order.Id); }
        return Task.CompletedTask;
    }
}

// 3. Explicit IComposer registration
public class MyNotificationComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.AddNotificationAsyncHandler<ProductCreatingNotification, ValidateProductHandler>();
        builder.AddNotificationAsyncHandler<OrderCreatedNotification, EnrichOrderHandler>();
        // Synchronous handlers are also supported via AddNotificationHandler<TNotification, THandler>()
    }
}
```

## Critical Rules & Common Mistakes

!!! tip "Async (`INotificationAsyncHandler<T>`) & Synchronous (`INotificationHandler<T>`) Handlers"
    `MerchelloNotificationPublisher` resolves **both** `INotificationAsyncHandler<TNotification>` (recommended for database, HTTP, or other async work) and synchronous `INotificationHandler<TNotification>`, executing them together in unified `[NotificationHandlerPriority]` order (preserving DI registration order when priorities tie). Both handler kinds appear in **Merchello > Notifications** and are checked by Roslyn analyzers `MERCH017` and `MERCH020`.

- **DI scope:** Publisher creates a fresh `AsyncServiceScope` (`CreateAsyncScope()`) per publish; constructor-inject `Scoped` services (including `IAsyncDisposable` services) safely.
- **Short-circuiting & cancellation:** `PublishCancelableAsync` returns `true` immediately if `notification.Cancel` is already set or on the first `CancelOperation(reason)` (even if that handler subsequently throws); higher-numbered handlers do not run. Caller-requested `CancellationToken` cancellation propagates as `OperationCanceledException`. Place validators in the Validation tier (`100–500`, i.e., `<= 500`).
- **When handlers run:** A handler that can cancel (`*Creating`, `*Saving`, `*Changing` and so on) runs before the change, and no database transaction is open while it runs. What it saves itself stays saved if the change is stopped or fails afterwards. Exception: `ProductSaving` for a product update or a bulk edit still runs inside the write transaction, so keep that one short and don't call other systems from it. `InvoiceSaving` shows the number the invoice is expected to get; the saved invoice can have a later one when another order comes first, unless your handler sets its own number.
- **After an order is saved:** `*Created`, `*Saved` and `*Changed` handlers run once Merchello has let go of the order, so they can call `IInvoiceService`, `IPaymentService` and the other services for any order. They run before the service call that caused them returns, except when that call is part of a larger step, such as a checkout payment: then they run at the end of that step. If the site stops in between, those notifications are lost and are not sent again after a restart, except the five for new orders and renewals that are [published again](#published-again).
- **State lifetime & built-in keys:** `notification.State` is scoped to a single notification instance across priority tiers — never copied from `*Saving` to `*Saved`. Built-in handlers use `State["UpsellSuggestions"]`, `State["EmailsQueued"]` / `State["LastEmailDeliveryId"]`, `State["WebhooksQueued"]` / `State["LastWebhookDeliveryId"]`, and `State["RecoveryHandled"]`.
- **Fault tolerance (`MERCH017`):** Always wrap side-effect handlers in `try`/`catch` and log without rethrowing (publisher also isolates exceptions per handler; `MERCH017` flags missing `try`/`catch` on both async and sync handlers).
- **Don't block checkout / avoid `*Saved` recursion / EF scope rules:** Offload slow HTTP calls to [Outbound Webhooks](../webhooks/webhooks-overview.md) or [Background Jobs](../background-jobs/background-jobs.md); guard re-saves in `*Saved` handlers; never call `BeginTransactionAsync()` inside `EFCoreScope` or parallelize DB calls with `Task.WhenAll` ([Umbraco EF Core Notes](../advanced/umbraco-ef-core.md)).

## Handler Priorities & Lifecycle Sequences

[`[NotificationHandlerPriority(int)]`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Notifications/NotificationHandlerPriorityAttribute.cs): **lower runs first** (default **`1000`**). Roslyn analyzer `MERCH020` (`NotificationHandlerPriorityRangeAnalyzer`) checks class-name ranges (`Digital` → `1500`, `Fulfilment` → `1800–1900`, `Timeline`/`Audit` → `2000`, `Email` → `2100`, `Webhook` → `2200`, `Ucp`/`Protocol` → `3000`).

| Priority | Stage | Built-In Handlers |
| ---: | --- | --- |
| `100–500` | Validation / pre-mutation | Custom validators (`CancelOperation`) & entity enrichment |
| `1000` | Core business logic | Default priority, startup handlers |
| `1500` | Post-payment & stock promotion | `AbandonedCheckoutConversionHandler` (completes/converts abandoned carts on `PaymentCreated`, `PaymentCaptured` & PO `InvoiceSaved`), `DigitalProductPaymentHandler` (creates download links & auto-completes digital-only orders on `PaymentCreated`/`PaymentCaptured`), `DraftOrderCheckoutCompletionHandler` (marks draft converted & revokes token), `BackorderPromotionHandler` (promotes `AwaitingStock` orders in FIFO order on `StockAdjusted`/`StockReleased`/`PaymentCreated`/`PaymentCaptured`) |
| `1550` | Specialized fulfilment | `GiftCardPurchaseFulfilmentHandler` (idempotently issues/activates purchased `LineItemType.GiftCard` on Paid), `SubscriptionCheckoutHandler` (provisions recurring `Subscription` records) |
| `1560` | Gift card clawback | `GiftCardRefundClawbackHandler` (cancels or suspends purchased gift cards when their money was refunded or charged back, their order or invoice was cancelled, or a payment dispute was opened; when a dispute ends, gives back or issues the cards the kept money covers) |
| `1600` | Risk, disputes & smart collections | `PaymentDisputeOrderHoldHandler` (puts unshipped orders `OnHold` on `PaymentDisputeOpened`), `SmartCollectionSyncNotificationHandler` (refreshes automated Smart Collection memberships on `ProductCreated`/`Saved` and stock changes before Search `2150`) |
| `1650` | SEO & URL history | `ProductUrlHistoryNotificationHandler` (records immutable URL change history without silent 301s and invalidates sitemap/redirect caches on `ProductCreated`/`Saved`/`Deleted`) |
| `1700` | Post-purchase upsells | `PaymentPostPurchaseHandler` (opens post-purchase hold window before 3PL `1800`) |
| `1800` | 3PL fulfilment | `FulfilmentOrderSubmissionHandler` (submits paid non-pickup orders on `PaymentCreated`/`PaymentCaptured`), `FulfilmentCancellationHandler` (cancels at 3PL), `FulfilmentHoldReleaseHandler` (submits on `OnHold` → `ReadyToFulfill`) |
| `1850` | Tax transaction sync | `TaxTransactionLifecycleHandler` (opt-in commit/record, void, and refund sync for `ITaxTransactionLifecycleProvider`s on `PaymentCreated`/`PaymentCaptured`/`InvoiceCancelled`/`PaymentRefunded`/`ReturnRefunded` for store credit) |
| `1900` | Post-fulfilment / links | `FulfilmentAutoShipmentHandler` (creates `Preparing` shipment), `PaymentLinkLifecycleHandler` (deactivates links on `InvoiceCancelled`/`PaymentCreated`/`PaymentCaptured`) |
| `2000` | Audit & timeline | `InvoiceTimelineHandler`, `FulfilmentTimelineHandler`, `AuditTrailHandler` (domain-wide compliance audit trail) |
| `2050` | Email enrichment | `UpsellEmailEnrichmentHandler` (populates `State["UpsellSuggestions"]`), `OrderStatusEmailEnrichmentHandler` (populates persistent HMAC-signed `OrderStatusUrl`) |
| `2100` | Email dispatch | `EmailNotificationHandler` (**49** notifications across **55** email topics) |
| `2150` | Search indexing | `SearchIndexNotificationHandler` (syncs active `ISearchProvider` on `ProductCreated`/`Saved`/`Deleted`) |
| `2175` | Review invitations | `ReviewInvitationTriggerHandler` (schedules deduplicated post-purchase review invitations on `OrderStatusChanged`, `ShipmentCreated`, `ShipmentStatusChanged`, and `PaymentCreated`) |
| `2200` | Webhooks, analytics & waitlist | `WebhookNotificationHandler` (**76** notifications across **73** webhook topics), `UpsellConversionHandler`, `BackInStockTriggerHandler` (signals restock waitlist alerts on `StockAdjusted`/`StockReleased`) |
| `2250` | Bridges & tracking | `AutoAddRemovalTracker` (tracks removed auto-add upsells), `MerchelloAutomateNotificationBridgeHandler` *(optional [`Umbraco.Community.Merchello.Automate`](../automation/index.md))* |
| `2300` | Auto-add upsells | `AutoAddUpsellHandler` (auto-adds upsell items on `BasketItemAdded`) |
| `3000` | Commerce protocols | `UcpOrderWebhookHandler` (ES256-signed UCP order/shipment webhooks), `UcpOrderPlacedHandler` (completes an agent's session when the buyer paid) |

### Key Lifecycle Sequences

- **Checkout:** `CheckoutAddressesChanging`/`Changed` → `OrderGroupingModifying`/`OrderGrouping` → `ShippingSelectionChanging`/`Changed` → `DiscountCodeApplying`/`Applied` → `InvoiceSaving` → `OrderCreating` → `OrderSaving`
- **Payment Confirmation:** `PaymentCreating` → `PaymentCreated` (handlers `1500` → `1550` → `1700` → `1800` → `1850` → `1900` → `2000` → `2050` → `2100` → `2175` → `2200` → `2250`) → deferred `InvoiceSaved` & `OrderCreated`
- **Fulfilment & Shipping:** `FulfilmentSubmitting`/`Submitted` (`1900` → `2000` → `2200`) → `ShipmentCreating`/`Created` → `ShipmentStatusChanging`/`Changed` → `OrderStatusChanging`/`Changed` / `OrderCustomStatusChanging`/`Changed`
- **Refund & Cancellation:** `PaymentRefunding`/`Refunded` (`1560`/`1850`/`2000`/`2100`/`2200`/`3000`) · `PaymentRefundFailed` (`1560`/`1855`/`2000`; a refund that counted as paid out did not reach the customer) · `InvoiceCancelling`/`Cancelled` (releases stock, claws back unspent purchased gift cards, voids external tax transactions, cancels payment links, emails/webhooks)

`OrderStatusChanged` is published once for every real change of status, after it is saved, whatever caused it. `OldStatus`, `NewStatus`, and `Reason` say what happened. When `SuppressCustomerMessages` is `true`, the change only followed from something else (a shipment, a submission to a provider, an expired or replaced checkout, a late payment, an import): do not message the customer about it. [Which email covers it instead](../email/email-overview.md#order-status-changes-that-do-not-send-orderstatus_changed). `InvoiceCancelled` has the same property: it is `true` when checkout replaces an unpaid invoice because the shopper changed something. `ShipmentCreated` and `ShipmentStatusChanged` have it too. For those it is `true` when a fulfilment provider cancels a shipment, or reports one that is [no longer news](../fulfilment/shipbob.md#shipment-emails) for the customer.

<span id="published-again"></span>When the site stops while a new order or a subscription renewal is announced, Merchello publishes `InvoiceSaved`, `OrderCreated`, `OrderSaved`, `InvoiceAggregateChanged` or `SubscriptionRenewed` again afterwards, so your handler can get them twice for the same order. If it does something outside Merchello, use the order or invoice ID to do that only once. Merchello does not store its own emails and webhooks twice.

## Available Notifications (221 Domain Classes)

Standard 6-event CRUD uses `Creating*`/`Created`, `Saving*`/`Saved`, `Deleting*`/`Deleted` (`*` = cancelable):

| Domain | Notifications |
| --- | --- |
| **Full CRUD (6 each)** | `Product`, `Customer` (+ `CustomerPasswordResetRequested`, `CustomerAccountActivationRequested`, `CustomerAccountActivated`, `CustomerMarketingConfirmationRequested`, `CustomersMerging*`/`Merged`, `CustomerDataExporting*`/`Exported`, `CustomerErasing*`/`Erased`), `CustomerSegment`, `Discount` (+ `StatusChanging*`/`Changed`), `UpsellRule` (+ `StatusChanging*`/`Changed`), `Supplier`, `Warehouse`, `TaxGroup`, `ShippingTaxOverride`, `ShippingOption` |
| **Invoices & Orders** | `Invoice` (`Saving*`/`Saved`, `Deleting*`/`Deleted`, `Cancelling*`/`Cancelled`, `Reminder`, `Overdue`, `PaidByEdit` (an edit lowered the total to what was already paid; handle it like a payment that completes the invoice), `InvoiceAggregateChanged`), `Order` (`Creating*`/`Created`, `Saving*`/`Saved`, `StatusChanging*`/`Changed`, `OrderCustomStatusChanging*`/`OrderCustomStatusChanged`), `OrderGroupingModifying*`/`OrderGrouping` |
| **Returns / RMA (12)** | `ReturnRequesting*`/`Requested`, `ReturnApproving*`/`Approved`, `ReturnRejecting*`/`Rejected`, `ReturnReceiving*`/`Received`, `ReturnRefunding*`/`Refunded`, `ReturnStatusChanging*`/`Changed` |
| **Reviews (6)** | `ReviewCreated`, `ReviewApproved`, `ReviewStatusChanged`, `ReviewReplied`, `ReviewDeleted`, `ReviewInvitationEmail` |
| **Payments & Shipments** | `Payment` (`Creating*`/`Created`, `Capturing*`/`Captured`, `Voiding*`/`Voided`, `Refunding*`/`Refunded`, `RefundFailed`, `Failed`, `DisputeOpened`, `DisputeResolved`), `SavedPaymentMethod` (`Creating*`/`Created`, `Deleting*`/`Deleted`), `Shipment` (`Creating*`/`Created`, `Saving*`/`Saved`, `StatusChanging*`/`Changed`) |
| **Basket & Checkout** | `BasketCreated`, `BasketClearing*`/`Cleared`, `BasketItemAdding*`/`Added`, `BasketItemRemoving*`/`Removed`, `BasketItemQuantityChanging*`/`Changed`, `BasketCurrencyChanging*`/`Changed`, `CheckoutAddressesChanging*`/`Changed`, `ShippingSelectionChanging*`/`Changed`, `DiscountCodeApplying*`/`Applied`/`Removed`, `StockValidationFailedAtCheckout` |
| **Abandoned Checkout** | `CheckoutAbandoned`, `CheckoutAbandonedFirst`, `CheckoutAbandonedReminder`, `CheckoutAbandonedFinal`, `CheckoutRecovered`, `CheckoutRecoveryConverted` |
| **Gift Cards (13)** | `GiftCardCreating*`/`Created`, `GiftCardActivating*`/`Activated`, `GiftCardRedeeming*`/`Redeemed`, `GiftCardReloading*`/`Reloaded`, `GiftCardBalanceAdjusted`, `GiftCardSuspended`, `GiftCardCancelled`, `GiftCardExpiring`, `GiftCardExpired` |
| **Draft Orders (4)** | `DraftOrderCreated`, `DraftOrderLinkSent`, `DraftOrderConverted`, `DraftOrderExpired` |
| **Subscriptions (10)** | `SubscriptionCreating*`/`Created`, `SubscriptionCancelling*`/`Cancelled`, `SubscriptionRenewed`, `SubscriptionPaymentFailed`, `SubscriptionTrialEnding`, `SubscriptionPaused`, `SubscriptionResumed`, `SubscriptionEnded` |
| **Inventory (9)** | `StockReserving*`/`Reserved`, `StockReleasing*`/`Released`, `StockAllocating*`/`Allocated`, `StockAdjusted`, `LowStock`, `BackInStock` |
| **Fulfilment, Digital & FX** | `FulfilmentSubmitting*`/`Submitted`, `FulfilmentSubmissionAttemptFailed`, `FulfilmentSubmissionFailed`, `FulfilmentInventoryUpdated`, `FulfilmentProductSynced`, `SupplierOrder`, `DigitalProductDelivered`, `ExchangeRatesRefreshed`, `ExchangeRateFetchFailed` |
| **Protocols (UCP) & Cache** | `AgentAuthenticating*`/`Authenticated`, `ProtocolCartCreating*`/`Created`/`Updating*`/`Updated`/`Canceled`, `ProtocolSessionCreating*`/`Created`/`Updating*`/`Updated`/`Completing*`/`Completed`, `ProtocolWebhookSending*`/`Sent`, `MerchelloCacheRefresherNotification` *(Umbraco cache refresher)* |

Browse all discovered notifications (including custom subclasses in host/plugin assemblies and domains such as `ExchangeRates`) and both async & sync registered handlers live under **Merchello > Notifications** (`GET /umbraco/api/v1/notifications`) with quick filters (`Cancelable`, `Unhandled`, `Shared priority`, `External assemblies`) and priority search.

## Related Topics

- [Email System](../email/email-overview.md) · [Outbound Webhooks](../webhooks/webhooks-overview.md) · [Fulfilment](../fulfilment/fulfilment-overview.md) · [Extension Manager](../extending/extension-manager.md) · [Umbraco EF Core Notes](../advanced/umbraco-ef-core.md) · [UCP Protocol](../ucp/ucp-overview.md) · [Internal Events Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/events-jobs-caching.md)
