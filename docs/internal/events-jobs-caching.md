# Events, Background Jobs, Caching, and Outbound Delivery

Verified against `Startup.cs`, `Constants.cs`, `src/Merchello.Core/Notifications/`, and hosted services.

## 1. Notification System

### Base Classes & Shared State
| Base Class | Use Case | Cancelable? | Carries `Entity`? |
| --- | --- | --- | --- |
| `MerchelloNotification` | Post-event observation | No | No |
| `MerchelloCancelableNotification<T>` | Pre-event validation/mutation | Yes (`CancelOperation(reason)`) | Yes |
| `MerchelloSimpleCancelableNotification` | Pre-event without single entity (e.g., stock ops) | Yes | No |

All notifications carry a `State` dictionary for passing data between handlers of different priorities.

### Handler Priority Registry (`[NotificationHandlerPriority(N)]`, lower runs first, default `1000`)

| Priority | Handler | Subscribed Notifications |
| ---: | --- | --- |
| 100–500 | *(custom validation)* | Reserved for blocking/validation handlers |
| 1000 | *(default)* | Default business logic; Umbraco startup handlers (`RunMerchMigration`, `EnsureBuiltInPaymentProvidersHandler`, `InitializeMerchelloDataTypesHandler`) |
| 1500 | `DigitalProductPaymentHandler` | `PaymentCreatedNotification` (creates download links, auto-completes digital-only orders) |
| 1500 | `AbandonedCheckoutConversionHandler` | `PaymentCreatedNotification` (marks abandoned checkout converted) |
| 1800 | `FulfilmentOrderSubmissionHandler` | `PaymentCreatedNotification` (submits to 3PL / Supplier Direct per trigger policy) |
| 1800 | `FulfilmentCancellationHandler` | `OrderStatusChangedNotification` (cancels at 3PL) |
| 1900 | `FulfilmentAutoShipmentHandler` | `FulfilmentSubmittedNotification` (creates preparing shipment for internal/Supplier Direct providers) |
| 1900 | `PaymentPostPurchaseHandler` | `PaymentCreatedNotification` (initializes post-purchase upsell window) |
| 2000 | `InvoiceTimelineHandler` | `OrderStatusChangedNotification`, `ShipmentCreatedNotification`, `PaymentCreatedNotification`, `PaymentRefundedNotification` |
| 2000 | `FulfilmentTimelineHandler` | `FulfilmentSubmittedNotification`, `FulfilmentSubmissionFailedNotification`, `FulfilmentSubmissionAttemptFailedNotification` |
| 2050 | `UpsellEmailEnrichmentHandler` | `OrderCreatedNotification` (attaches upsell recommendations to email context) |
| 2100 | `EmailNotificationHandler` | 24 notifications (Orders, Invoices, Payments, Customers, Shipments, LowStock, Checkout/Abandoned, Digital, SupplierOrder) — fault-tolerant (catches/logs, never rethrows) |
| 2200 | `WebhookNotificationHandler` | 38 notifications across 11 categories — fault-tolerant (catches/logs, never rethrows) |
| 2200 | `UpsellConversionHandler` | `OrderCreatedNotification` (attributes upsell conversions from impressions) |
| 2300 | `AutoAddUpsellHandler` | `BasketItemAddedNotification` (auto-adds configured upsell items) |
| 2300 | `AutoAddRemovalTracker` | `BasketItemRemovedNotification` (prevents re-adding customer-removed auto-add upsells) |
| 3000 | `UcpOrderWebhookHandler` | `OrderStatusChangedNotification`, `ShipmentCreatedNotification`, `ShipmentSavedNotification` (signed UCP agent webhooks) |

### Notification Inventory (155 Domain Classes + 3 Base Classes)
Standard 6-event CRUD (`Creating✓`/`Created`, `Saving✓`/`Saved`, `Deleting✓`/`Deleted`; `✓` = cancelable):
- **Full CRUD (6):** `Product`, `Customer` (+`PasswordResetRequested`), `CustomerSegment`, `Discount` (+`StatusChanging✓`/`Changed`), `UpsellRule` (+`StatusChanging✓`/`Changed`), `Supplier`, `Warehouse`, `TaxGroup`, `ShippingTaxOverride`, `ShippingOption`.
- **Subset CRUD:** `Invoice` (`Saving✓`/`Saved`, `Deleting✓`/`Deleted`, `Cancelling✓`/`Cancelled`, `Reminder`, `Overdue`, `InvoiceAggregateChangedNotification`), `Order` (`Creating✓`/`Created`, `Saving✓`/`Saved`, `StatusChanging✓`/`Changed`), `Shipment` (`Creating✓`/`Created`, `Saving✓`/`Saved`, `StatusChanging✓`/`Changed`), `Payment` (`Creating✓`/`Created`, `Refunding✓`/`Refunded`), `SavedPaymentMethod` (`Creating✓`/`Created`, `Deleting✓`/`Deleted`).
- **Basket & Checkout:** `BasketCreated`, `BasketClearing✓`/`Cleared`, `BasketItemAdding✓`/`Added`, `BasketItemRemoving✓`/`Removed`, `BasketItemQuantityChanging✓`/`Changed`, `BasketCurrencyChanging✓`/`Changed`, `CheckoutAddressesChanging✓`/`Changed`, `DiscountCodeApplying✓`/`Applied`/`Removed`, `ShippingSelectionChanging✓`/`Changed`, `StockValidationFailedAtCheckout`, `OrderGroupingModifying✓`/`OrderGrouping`.
- **Abandoned Checkout:** `CheckoutAbandoned`, `CheckoutAbandonedFirst`, `CheckoutAbandonedReminder`, `CheckoutAbandonedFinal`, `CheckoutRecovered`, `CheckoutRecoveryConverted`.
- **Inventory:** `StockReserving✓`/`Reserved`, `StockReleasing✓`/`Released`, `StockAllocating✓`/`Allocated`, `StockAdjusted`, `LowStock`.
- **Fulfilment, Digital & Exchange Rates:** `FulfilmentSubmitting✓`/`Submitted`, `FulfilmentSubmissionAttemptFailed`, `FulfilmentSubmissionFailed`, `FulfilmentInventoryUpdated`, `FulfilmentProductSynced`, `SupplierOrderNotification`, `DigitalProductDelivered`, `ExchangeRatesRefreshed`, `ExchangeRateFetchFailed` (includes `ConsecutiveFailureCount`).
- **Protocols (UCP):** `AgentAuthenticating✓`/`Authenticated`, `ProtocolCartCreating✓`/`Created`, `ProtocolCartUpdating✓`/`Updated`, `ProtocolCartCanceled`, `ProtocolSessionCreating✓`/`Created`, `ProtocolSessionUpdating✓`/`Updated`, `ProtocolSessionCompleting✓`/`Completed`, `ProtocolWebhookSending✓`/`Sent`.
- **Caching:** `MerchelloCacheRefresherNotification`.

## 2. Outbound Delivery Bridges (Webhooks & Email)

Both systems share the `OutboundDelivery` entity (`DeliveryType`: `Webhook=0`, `Email=1`) and retry/cleanup via `OutboundDeliveryJob`.

### Runtime Bridge Semantics
- `BasketCreatedNotification` → `basket.created` webhook; `BasketItemAdded`/`Removed`/`QuantityChanged`/`Cleared` → `basket.updated` webhook.
- `CustomerSavedNotification` → `customer.updated` (both Email & Webhooks).
- `ShipmentCreatedNotification` → both `shipment.created` and `shipment.preparing` emails; `ShipmentStatusChangedNotification` → `shipment.shipped` / `shipment.delivered` / `shipment.cancelled`.
- `PaymentCreatedNotification` → both `payment.created` and `invoice.paid`; `PaymentRefundedNotification` → both `payment.refunded` and `invoice.refunded`.

### Webhooks (`IWebhookService`, `IWebhookDispatcher`, `IWebhookTopicRegistry`)
- **Flow:** `Notification → WebhookNotificationHandler (2200) → QueueDeliveryAsync() → OutboundDelivery(Pending) → atomic claim (Pending/Retrying → Sending) → SendAsync() → Succeeded / Retrying / Abandoned`.
- **Topics:** 36 subscription topics across 11 categories (`Constants.WebhookTopics`); `test.ping` is internal-only.
- **Auth:** `HmacSha256` (default, `X-Merchello-Hmac-SHA256`), `HmacSha512`, `BearerToken`, `ApiKey`, `BasicAuth`, `None`.
- **Reliability:** Missing subscription → terminal `Abandoned` (non-throwing). Stale `Sending` rows auto-requeue after max timeout + grace. Named `Webhooks` `HttpClient` uses `Timeout.InfiniteTimeSpan` with per-subscription linked `CancellationToken`. Payloads exceeding `Webhooks:MaxPayloadSizeBytes` are rejected as terminal `Abandoned`.
- **UI/API delivery status filter:** `GET /umbraco/api/v1/webhooks/{id}/deliveries?statuses=Pending&statuses=Retrying` (or single `?status=`). UI tabs: `Failed` = `Failed + Abandoned`, `Pending` = `Pending + Retrying`.

### Email (`IEmailService`, `IEmailConfigurationService`, `IEmailTopicRegistry`)
- **Flow:** `Notification → EmailNotificationHandler (2100) → GetEnabledByTopicAsync() → QueueDeliveryAsync() → OutboundDeliveryJob → DeliverAsync() → Umbraco IEmailSender`.
- **Topics:** 29 topics across 9 categories (`Constants.EmailTopics`).
- **Rendering & Retry:** Razor views (`/App_Plugins/Merchello/Views/Emails/{0}.cshtml`, `/Views/Emails/{0}.cshtml`) + MJML (`IMjmlCompiler`) + `{{token}}` resolution (`IEmailTokenResolver`) + `IEmailAttachmentResolver`. Template render failure marks entry `Failed` immediately; send failures move to `Retrying` until `Email:MaxRetries`, then `Failed`. Cleanup uses `Email:DeliveryRetentionDays` and excludes active (`Pending`, `Retrying`, `Sending`) rows.

## 3. Background Jobs (15 Hosted `BackgroundService` Workers in `Startup.cs`)

All DB-accessing jobs MUST follow the `HostedServiceRuntimeGate` pattern (see [ef-core-and-migrations.md](ef-core-and-migrations.md)).

| Job | Location | Responsibility |
| --- | --- | --- |
| `ExchangeRateRefreshJob` | `ExchangeRates/Services/` | Refreshes exchange rates on schedule; publishes refreshed/failed notifications |
| `DiscountStatusJob` | `Discounts/Services/` | Transitions `Scheduled → Active → Expired` discounts |
| `UpsellStatusJob` | `Upsells/Services/` | Transitions `Scheduled → Active → Expired` upsell rules, releases expired post-purchase `OnHold` orders, and cleans up old `UpsellEvent` rows |
| `OutboundDeliveryJob` | `Webhooks/Services/` | Processes webhook & email retry queues; purges expired completed/abandoned logs |
| `UcpSigningKeyRotationJob` | `Protocols/Webhooks/` | Rotates UCP ES256 webhook signing keys per policy |
| `InvoiceReminderJob` | `Accounting/Services/` | Dispatches due-soon (`InvoiceReminderNotification`) and overdue (`InvoiceOverdueNotification`) notices |
| `AbandonedCheckoutDetectionJob` | `Checkout/Services/` | Marks abandoned carts, sends 3-stage recovery email sequence, expires old records |
| `FulfilmentRetryJob` | `Fulfilment/Services/` | Retries failed 3PL order submissions |
| `FulfilmentPollingJob` | `Fulfilment/Services/` | Polls 3PL providers for order/shipment status updates |
| `FulfilmentCleanupJob` | `Fulfilment/Services/` | Purges old `FulfilmentSyncLog` / `FulfilmentWebhookLog` records |
| `EmailAttachmentCleanupJob` | `Email/Services/` | Deletes orphaned temporary email attachment files |
| `ProductFeedRefreshJob` | `ProductFeeds/Services/` | Rebuilds enabled Google Shopping product & promotion XML snapshots |
| `ProductSyncWorkerJob` | `ProductSync/Services/` | Executes queued CSV product import/export runs |
| `ProductSyncCleanupJob` | `ProductSync/Services/` | Cleans up expired product sync runs and stored CSV artifacts |
| `PresenceCleanupHostedService` | `Merchello/Presence/Services/` | Sweeps stale SignalR backoffice editing-presence entries |

## 4. Caching & Rate Limiting

### Distributed Caching (`ICacheService` + `MerchelloCacheRefresher`)
Wraps Umbraco `AppCaches` with `GetOrCreateAsync(key, factory, ttl, tags)` (async per-key semaphore stampede coalescing — no sync-over-async), bounded TTL-aware tag tracking (`MaxTrackedKeys = 50_000`), `RemoveAsync(key)`, `RemoveByTagAsync(tag)`, and distributed invalidation via `MerchelloCacheRefresher` + `DistributedCache`.

**Verified keys & prefixes (`Constants.CacheKeys` & services):**
- `merchello:exchange-rates:` (tag `merchello-exchange-rates`)
- `shipping-quote:` (tag `shipping-quotes`) — *note: not `merchello:shipping:`*
- `merchello:locality:` / `merchello:locality:regions:` (tag `merchello:locality:`)
- `merchello:tax-rate:` (tag `merchello:tax`)
- `merchello:products:google-shopping-taxonomy:` (tag `merchello:products:google-shopping-taxonomy`)
- `merchello:store-settings:` (tag `merchello:store-settings`)
- `merchello:product-feeds:`, `merchello:google-auto-discount:public-key`, `merchello:upsells:active`
- `merchello:protocols:{agent-profile,capabilities,manifest,signing-keys}`
- `MerchelloCheckout_` (checkout session prefix) and per-request `HttpContext.Items` keys (`merchello:Basket`, `merchello:DisplayContext`, `merchello:ShippingLocation`, `merchello:CurrencyOverride`, `merchello:AvailableCountries`, etc.)

### Rate Limiting
- **ASP.NET Core Rate Limiter (`Startup.cs`):** Partitioned fixed-window `"downloads"` policy (30 req/min per user/IP, queue 5, oldest-first, `429 TooManyRequests`) mounted in `UmbracoPipelineFilter.PostRouting` and applied to `DownloadsController`.
- **Application-level (`IRateLimiter` / `AtomicRateLimiter`):** Singleton thread-safe bounded (`MaxBuckets = 50_000`) fixed-window per-key rate limiter used across 8 built-in call sites (checkout discount codes, forgot-password, address lookup, cart recovery, checkout log, payment session creation, payment webhooks via `IWebhookSecurityService`). See [rate-limiting-v2.md](../future/rate-limiting-v2.md) for planned centralized middleware.
