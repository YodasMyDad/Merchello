# Events, Background Jobs, Caching, and Outbound Delivery

Canonical internal registry verified against `src/Merchello/DependencyInjection/MerchelloBuilderExtensions.*.cs`, `Constants.cs`, `src/Merchello.Core/Notifications/`, and hosted services.

## 1. Notification System

### Base Classes & Shared State
| Base Class | Use Case | Cancelable? | Carries `Entity`? |
| --- | --- | --- | --- |
| `MerchelloNotification` | Post-event observation | No | No |
| `MerchelloCancelableNotification<T>` | Pre-event validation/mutation | Yes (`CancelOperation(reason)`) | Yes |
| `MerchelloSimpleCancelableNotification` | Pre-event without single entity (e.g. stock ops) | Yes | No |

All notifications carry `State` (`Dictionary<string, object>`) for passing data across priority tiers on a single notification instance (never copied from `*Saving` to `*Saved`). `MerchelloNotificationPublisher` (Singleton) resolves **both** `INotificationAsyncHandler<T>` and synchronous `INotificationHandler<T>` inside `CreateAsyncScope()`, runs them in unified `[NotificationHandlerPriority]` order (stable DI registration order on ties), propagates caller `OperationCanceledException` in `PublishCancelableAsync`, and short-circuits whenever `notification.Cancel` is set (including before a handler throws). `NotificationDiscoveryService` (Singleton, instance-scoped cache) inspects `NotificationServiceDescriptors` for closed and open-generic async/sync handlers (filtering `!d.IsKeyedService`, avoiding factory invocation on concrete return types, and protecting singletons from captive scoped probes/disposal) without fabricating unregistered handlers, maps `<= 500` to Validation, and categorizes `ExchangeRates`. `MERCH017` and `MERCH020` analyze both async and sync handlers (enforcing unconditional catch-all / cancellation-only catch filters, flagging unguarded invocations, and resolving helper methods semantically across overloads, generics, partial classes, and base classes).

### Handler Priority Registry (`[NotificationHandlerPriority(N)]`, lower first, default `1000`)

| Priority | Handler | Subscribed Notifications / Role |
| ---: | --- | --- |
| 100–500 | *(custom validation)* | Reserved for blocking/validation handlers |
| 1000 | *(default / startup)* | Business logic + startup/security/cache (`UmbracoApplicationStartingNotification` primary + `UmbracoApplicationStartedNotification` retry-only: `EnsureAdminSectionAccessHandler`, `EnsureMerchelloPermissionsHandler`, `RunMerchMigration`, `EnsureBuiltInPaymentProvidersHandler`, `EnsureDefaultReturnReasonsHandler`, `EnsureProductVendorAndTagsBackfillHandler`, `EnsureProductCollectionSlugBackfillHandler`, `InitializeMerchelloDataTypesHandler`, `LogStoreConfigurationDiagnosticsHandler`; `UmbracoApplicationStoppingNotification`: `ResetMerchelloStartupStateHandler`; `MerchelloUserGroupPrivilegeGuardHandler`, `MerchelloProviderCacheInvalidationHandler`) |
| 1500 | `BackorderPromotionHandler` | `StockAdjustedNotification`, `StockReleasedNotification` (strict FIFO promotion of `OrderStatus.AwaitingStock` orders to `ReadyToFulfill` via `IBackorderPromotionService`; catches/logs, never rethrows) |
| 1500 | `DigitalProductPaymentHandler` | `PaymentCreatedNotification`, `PaymentCapturedNotification` (download links, auto-completes digital-only orders) |
| 1500 | `AbandonedCheckoutConversionHandler` | `PaymentCreatedNotification`, `PaymentCapturedNotification`, `InvoiceSavedNotification` (deletes never-abandoned `Active` rows; converts abandoned checkout & expires siblings) |
| 1500 | `DraftOrderCheckoutCompletionHandler` | `PaymentCreatedNotification`, `PaymentCapturedNotification`, `InvoiceSavedNotification` (completes `DraftOrder` & revokes payment link token) |
| 1550 | `GiftCardPurchaseFulfilmentHandler` | `PaymentCreatedNotification`, `PaymentCapturedNotification` (activates/issues purchased `LineItemType.GiftCard` cards) |
| 1550 | `SubscriptionCheckoutHandler` | `PaymentCreatedNotification`, `PaymentCapturedNotification` (idempotently provisions `Subscription` rows for recurring items) |
| 1600 | `PaymentDisputeOrderHoldHandler` | `PaymentDisputeOpenedNotification` (places unshipped orders `Pending`/`ReadyToFulfill`/`Processing` into `OnHold`) |
| 1600 | `SmartCollectionSyncNotificationHandler` | `ProductCreatedNotification`, `ProductSavedNotification`, `StockAdjustedNotification`, `StockReservedNotification`, `StockAllocatedNotification`, `StockReleasedNotification` (incrementally refreshes automated Smart Collection memberships & ancestor `ExplodeComponents` bundles before Search `2150` / Webhooks `2200`; catches/logs, never rethrows) |
| 1650 | `ProductUrlHistoryNotificationHandler` | `ProductCreatedNotification`, `ProductSavedNotification`, `ProductDeletedNotification` (records immutable `Pending` `ProductUrlHistory` rows when `RootUrl`, localized translation slug, or variant `Url` changes — never auto-creates 301 redirects; skips during `ISeedDataInstallationState.IsInstalling`; invalidates `CacheTags.Sitemap` & `CacheTags.Redirects`; catches/logs, never rethrows) |
| 1700 | `PaymentPostPurchaseHandler` | `PaymentCreatedNotification` (initializes post-purchase upsell hold window before fulfilment; ignores `"Post-purchase upsell"`) |
| 1800 | `FulfilmentOrderSubmissionHandler` | `PaymentCreatedNotification`, `PaymentCapturedNotification` (submits to 3PL / Supplier Direct per trigger policy) |
| 1800 | `FulfilmentHoldReleaseHandler` | `OrderStatusChangedNotification` (submits paid orders on `OnHold → ReadyToFulfill` and `AwaitingStock → ReadyToFulfill`) |
| 1800 | `FulfilmentCancellationHandler` | `OrderStatusChangedNotification` (best-effort 3PL cancel) |
| 1850 | `TaxTransactionLifecycleHandler` | `PaymentCreatedNotification`, `PaymentCapturedNotification`, `InvoiceCancelledNotification`, `PaymentRefundedNotification` (opt-in commit/record, void, and refund sync for `ITaxTransactionLifecycleProvider`s) |
| 1900 | `FulfilmentAutoShipmentHandler` | `FulfilmentSubmittedNotification` (creates `Preparing` shipment for internal/Supplier Direct) |
| 1900 | `PaymentLinkLifecycleHandler` | `InvoiceCancelledNotification`, `PaymentCreatedNotification`, `PaymentCapturedNotification` (deactivates external payment links) |
| 2000 | `InvoiceTimelineHandler` | `OrderStatusChanged`, `OrderCustomStatusChanged`, `ShipmentCreated`, `ShipmentStatusChanged` (`ReadyForPickup`/`PickedUp` with collector & confirming staff), `Payment{Created,Captured,Voided,Refunded,Failed,DisputeOpened,DisputeResolved}`, `Return{Requested,Approved,Rejected,Received,Refunded,StatusChanged}` |
| 2000 | `FulfilmentTimelineHandler` | `Fulfilment{Submitted,SubmissionFailed,SubmissionAttemptFailed}` |
| 2050 | `OrderStatusEmailEnrichmentHandler` | `Invoice{Saved,Cancelled,Reminder,Overdue}`, `Order{Created,StatusChanged,CustomStatusChanged}`, `Payment{Created,Captured,Refunded}`, `Shipment{Created,StatusChanged,Saved}` (enters invoice's owning store scope and attaches persistent HMAC-signed `State["OrderStatusUrl"]` for `{{orderStatusUrl}}`) |
| 2050 | `UpsellEmailEnrichmentHandler` | `OrderCreated`, `InvoiceSaved`, `PaymentCreated`, `PaymentCaptured` (attaches `State["UpsellSuggestions"]`) |
| 2100 | `EmailNotificationHandler` | **35** notifications across **40** topics / **11** categories; switches `IStoreContext` to entity's owning store (preventing All-Stores cross-tenant dispatch); inline dispatch (5s budget); sets `State["EmailsQueued"]` + `State["LastEmailDeliveryId"]` (including `PaymentCapturedNotification`); catches/logs, never rethrows |
| 2150 | `SearchIndexNotificationHandler` | `Product{Created,Saved,Deleted}`, `Stock{Adjusted,Allocated,Released,Reserved}`, `Review{Approved,StatusChanged,Deleted}`, `OrderStatusChanged` (`Completed`), `Invoice{Cancelled,Deleted}` (incremental active `ISearchProvider` index updates including rating & bestselling metrics; collection mutations also refresh search & invalidate `CacheTags.Search`) |
| 2200 | `WebhookNotificationHandler` | **67** notifications across **63** registered topics / **14** categories (`WebhookTopicRegistry.cs`); switches `IStoreContext` to entity's owning store (preventing All-Stores cross-tenant exfiltration); sets `State["WebhooksQueued"]` + `State["LastWebhookDeliveryId"]`; catches/logs, never rethrows |
| 2200 | `BackInStockTriggerHandler` | `StockAdjustedNotification`, `StockReleasedNotification` (signals `IBackInStockNotificationTrigger` on stock increase, `TrackStockDisabled`, or reservation release so `BackInStockNotificationJob` runs promptly; catches/logs, never rethrows) |
| 2200 | `UpsellConversionHandler` | `OrderCreatedNotification` (attributes conversions from `MerchelloUpsellImpressions`) |
| 2250 | `AutoAddRemovalTracker` | `BasketItemRemovedNotification` (tracks customer-removed auto-add items before `2300`) |
| 2250 | `MerchelloAutomateNotificationBridgeHandler` | Optional `Merchello.Automate` bridge (45 triggers); short-circuits on `!Enabled`, `IsInstalling`, `IsSuppressed`, or `!HasSubscribersAsync`; never rethrows |
| 2300 | `AutoAddUpsellHandler` | `BasketItem{Added,QuantityChanged,Removed}` (auto-adds upsell items / removes orphaned triggers) |
| 3000 | `UcpOrderWebhookHandler` | `OrderStatusChanged`, `Shipment{Created,StatusChanged,Saved}`, `PaymentRefunded` (signed UCP agent webhooks) |

### Notification Families (`src/Merchello.Core/Notifications/`)
Authoritative classes live under `src/Merchello.Core/Notifications/` (`✓` = cancelable; standard CRUD = `Creating✓/Created`, `Saving✓/Saved`, `Deleting✓/Deleted`):
- **Full CRUD:** `Product`, `ProductReview` (`Review{Approved,StatusChanged,Deleted}`), `Customer` (+`PasswordResetRequested`, `MarketingConfirmationRequested`, `AccountActivationRequested`, `AccountActivated`, `CustomersMerging✓/Merged`, `CustomerDataExporting✓/Exported`, `CustomerErasing✓/Erased` — zero PII, skips `CustomerSaved/Deleted`), `CustomerSegment`, `Discount` (+`StatusChanging✓/Changed`), `UpsellRule` (+`StatusChanging✓/Changed`), `Supplier`, `Warehouse`, `TaxGroup`, `ShippingTaxOverride`, `ShippingOption`.
- **Orders, Returns, Payments & Commerce:** `Invoice` (`Saving✓/Saved`, `Deleting✓/Deleted`, `Cancelling✓/Cancelled`, `Reminder`, `Overdue`, `InvoiceAggregateChanged`), `Order` (`Creating✓/Created`, `Saving✓/Saved`, `StatusChanging✓/Changed`, `OrderCustomStatusChanging✓/Changed`), `Return` (12 classes: `Requesting✓/Requested`, `Approving✓/Approved`, `Rejecting✓/Rejected`, `Receiving✓/Received`, `Refunding✓/Refunded`, `StatusChanging✓/Changed`), `Shipment` (`Creating✓/Created`, `Saving✓/Saved`, `StatusChanging✓/Changed`), `Payment` (`Creating✓/Created`, `Capturing✓/Captured`, `Voiding✓/Voided`, `Refunding✓/Refunded`, `Failed`, `DisputeOpened`, `DisputeResolved`), `SavedPaymentMethod` (`Creating✓/Created`, `Deleting✓/Deleted`).
- **Gift Cards, Draft Orders & Subscriptions:** `GiftCard` (13 classes: `Creating✓/Created`, `Activating✓/Activated`, `Redeeming✓/Redeemed`, `Reloading✓/Reloaded`, `BalanceAdjusted`, `Suspended`, `Cancelled`, `Expiring`, `Expired`), `DraftOrder` (4 classes: `Created`, `LinkSent`, `Converted`, `Expired`), `Subscription` (10 classes: `Creating✓/Created`, `Renewed`, `PaymentFailed`, `TrialEnding`, `Paused`, `Resumed`, `Cancelling✓/Cancelled`, `Ended`).
- **Basket, Checkout & Recovery:** `BasketCreated`, `BasketClearing✓/Cleared`, `BasketItem{Adding✓/Added,Removing✓/Removed,QuantityChanging✓/Changed}`, `BasketCurrencyChanging✓/Changed`, `CheckoutAddressesChanging✓/Changed`, `DiscountCode{Applying✓/Applied/Removed}`, `ShippingSelectionChanging✓/Changed`, `StockValidationFailedAtCheckout`, `OrderGroupingModifying✓/OrderGrouping`, `Checkout{Abandoned,AbandonedFirst,AbandonedReminder,AbandonedFinal,Recovered,RecoveryConverted}`.
- **Inventory, Fulfilment, Digital, FX, UCP, Cache:** `Stock{Reserving✓/Reserved,Releasing✓/Released,Allocating✓/Allocated,Adjusted}`, `LowStock`, `BackInStockNotification`, `Fulfilment{Submitting✓/Submitted,SubmissionAttemptFailed,SubmissionFailed,InventoryUpdated,ProductSynced}`, `SupplierOrder`, `DigitalProductDelivered`, `ExchangeRatesRefreshed`, `ExchangeRateFetchFailed` (`ConsecutiveFailureCount`), `AgentAuthenticating✓/Authenticated`, `ProtocolCart{Creating✓,Created,Updating✓,Updated,Canceled}` (published by `UCPProtocolAdapter`), `ProtocolSession{Creating✓,Created,Updating✓,Updated,Completing✓,Completed}`, `ProtocolWebhookSending✓/Sent`, `MerchelloCacheRefresherNotification`.

## 2. Outbound Delivery Bridges (Webhooks & Email)

Shared entity `OutboundDelivery` (`DeliveryType`: `Webhook=0`, `Email=1`), retried & purged by `OutboundDeliveryJob`.

### Shared Runtime Bridge Mappings
- `BasketCreated` → `basket.created` webhook; `BasketItem{Added,Removed,QuantityChanged}/Cleared` → `basket.updated` webhook; `CustomerSaved` → `customer.updated` (Email & Webhook).
- `ShipmentCreated` → `shipment.created` always + `shipment.preparing` when `Status == Preparing` (+ `shipment.created` webhook); `ShipmentStatusChanged` → `shipment.{ready_for_pickup,shipped,picked_up,delivered,cancelled}` emails + `shipment.status_changed` webhook.
- `PaymentCreated` → `payment.created` & `invoice.paid` emails + `invoice.paid` webhook; `PaymentCaptured` → `invoice.paid` email & webhook; `PaymentFailed` → `payment.failed` email; `PaymentRefunded` → `payment.refunded` & `invoice.refunded` emails + `invoice.refunded` webhook.

### Webhooks (`IWebhookService`, `IWebhookDispatcher`, `IWebhookTopicRegistry`)
- **Flow:** `WebhookNotificationHandler (2200)` → `QueueDeliveryAsync()` → persist `Pending` rows → bounded inline dispatch (5s shared budget; requeues without burning an attempt if subscriber timeout >5s) → atomic claim (`Pending`/`Retrying` → `Sending`) → `SendAsync()` → `Succeeded`/`Retrying`/`Failed` (`test.ping`)/`Abandoned`.
- **Topics:** 63 registered topics across 14 categories in `WebhookTopicRegistry.cs` (`test.ping` is internal-only).
- **Auth & Secret Hygiene:** `HmacSha256` (default, `X-Merchello-Hmac-SHA256`), `HmacSha512`, `BearerToken`, `ApiKey`, `BasicAuth`, `None`. Missing/undecryptable secrets fail closed. `Secret`, `AuthHeaderValue`, and custom `Headers` encrypt via `IProviderSettingsProtector` (`dp::v1::`). `POST /webhooks` & `POST /webhooks/{id}/regenerate-secret` return plaintext `Secret` once; subsequent `GET`/`PUT` omit it (`HasAuthHeaderValue`). Reserved headers (`Host`, `Content-Length`, `Transfer-Encoding`, `Content-Type`, `X-Merchello-*`) & CRLF rejected; `OutboundDelivery.RequestHeaders` redacts auth/custom values as `[REDACTED]`.
- **Reliability:** Deleting a subscription abandons its `Pending`/`Retrying` deliveries; stale `Sending` auto-requeues; named `Webhooks` client uses `Timeout.InfiniteTimeSpan` + `UrlSecurityValidator.CreateSafeSocketsHttpHandler()` (`AllowAutoRedirect = false`) + linked per-subscription timeout; honors `Retry-After` on `429`/`503`; rejects payloads >`Webhooks:MaxPayloadSizeBytes` as `Abandoned`. `GET`/`POST retry` delivery endpoints enforce `DeliveryType == Webhook` (`404` on email, `409` if `Sending`); UI tabs map `Failed = Failed + Abandoned`, `Pending = Pending + Sending + Retrying`.

### Email (`IEmailService`, `IEmailConfigurationService`, `IEmailTopicRegistry`)
- **Flow:** `EmailNotificationHandler (2100)` → `GetEnabledByTopicAsync()` → `QueueDeliveryAsync()` → `TryDeliverInlineAsync()` (5s budget) → `OutboundDeliveryJob` → `DeliverAsync()` → Umbraco `IEmailSender`.
- **Topics:** 55 topics across 13 categories (`EmailTopicRegistry.cs`, 48 handled notifications, incl. `customer.account_activation`, `shipment.ready_for_pickup`, `shipment.picked_up`, and `inventory.back_in_stock` with RFC 8058 `List-Unsubscribe` headers), 41 built-in compiled RCL MJML templates (40 starter presets, including `CustomerAccountActivation.cshtml`, all 8 `subscription.*` topics, Click & Collect pickup emails, and `BackInStock.cshtml`). Rendering/MJML/token/attachment details live in [digital-email-and-actions.md](subsystems/digital-email-and-actions.md).

## 3. Background Jobs (25 Workers in `MerchelloBuilderExtensions.BackgroundJobs.cs`)

All DB workers follow [ef-core-and-migrations.md](ef-core-and-migrations.md) (`HostedServiceRuntimeGate`, `ISeedDataInstallationState.IsInstalling`, scheduling-node guards, `IStoreContext.BeginScope`).

| Job | Area | Responsibility |
| --- | --- | --- |
| `ExchangeRateRefreshJob` | `ExchangeRates` | Refreshes exchange rates; publishes refreshed/failed notifications |
| `DiscountStatusJob` | `Discounts` | Transitions `Scheduled → Active → Expired` discounts |
| `UpsellStatusJob` | `Upsells` | Transitions upsell rules, releases expired post-purchase `OnHold` orders, prunes old `UpsellEvent`s |
| `OutboundDeliveryJob` | `Webhooks` | Retries webhook & email queues (isolated); purges expired logs hourly |
| `UcpSigningKeyRotationJob` | `Protocols` | Rotates UCP ES256 keys and prunes expired protocol sessions/idempotency records |
| `InvoiceReminderJob` | `Accounting` | Sends due-soon (`InvoiceReminder`) and overdue (`InvoiceOverdue`) notifications |
| `UnpaidInvoiceExpirationJob` | `Accounting` | Expires stale unpaid checkout ghost invoices (`UnpaidInvoiceExpirationHours`, 24h) under `InvoicePaymentLocks`, reverses abandoned split-tender gift cards, skips pending async payments within 14d TTL, & releases stock/coupons |
| `AbandonedCheckoutDetectionJob` | `Checkout` | Marks abandoned carts, drives 3-stage recovery emails, expires old recoveries |
| `BasketCleanupJob` | `Checkout` | Purges stale anonymous baskets (`AnonymousBasketRetentionDays`, 30d) without active checkouts/unpaid invoices |
| `CustomUploadCleanupJob` | `Checkout` | Purges orphaned custom line-item uploads under `App_Data/Merchello/CustomUploads` |
| `FulfilmentRetryJob` / `PollingJob` / `CleanupJob` | `Fulfilment` | Retries failed 3PL submissions, polls 3PL statuses, purges `Fulfilment{Sync,Webhook}Logs` |
| `EmailAttachmentCleanupJob` | `Email` | Deletes expired temporary email attachment folders (`AttachmentRetentionHours`, 72h) |
| `ProductFeedRefreshJob` | `ProductFeeds` | Rebuilds enabled Google Shopping & OpenAI product feed artifacts |
| `ProductSyncWorkerJob` / `CleanupJob` | `ProductSync` | Runs queued legacy Shopify CSV runs and purges expired runs/artifacts |
| `DataSyncWorkerJob` / `CleanupJob` | `DataSync` | Runs queued universal DataSync sessions and purges expired sessions/files |
| `McpMaintenanceJob` | `Mcp` | Expires/purges OAuth requests/codes/grants/API keys/proposals; nulls completed proposal payloads >90d |
| `GiftCardExpirationJob` | `GiftCards` | Expires past-expiry active gift cards and emits expiring-soon notifications |
| `DraftOrderExpiryJob` | `DraftOrders` | Expires timed draft-order payment links and releases draft inventory holds |
| `ProductPublishingScheduleJob` | `Products` | Promotes `Scheduled` products at `PublishAtUtc`, archives past `UnpublishAtUtc`, invalidates `CacheTags.Sitemap`, and detects scheduled price sale (`SaleStartUtc`/`SaleEndUtc`) transitions to reindex search, refresh Smart Collections, and invalidate catalog/search caches |
| `BackInStockNotificationJob` | `BackInStock` | Debounced signal-driven (+ 2m safety poll) multi-store worker dispatching FIFO batched `BackInStockNotification` restock alerts when tracked stock or exploded bundle capacity transitions `<= 0 → > 0`, expiring stale waitlist rows |
| `SmartCollectionReconciliationJob` | `Products` | Periodically (`15m`, `60s` startup delay) reconciles automated Smart Collection memberships (rolling `DateCreated` windows & out-of-band catalog/stock changes) on scheduling nodes |
| `PresenceCleanupHostedService` | `Merchello/Presence` | Sweeps stale SignalR backoffice editing-presence entries |

## 4. Caching & Rate Limiting

### Distributed Caching (`ICacheService` + `MerchelloCacheRefresher`)
Wraps Umbraco `AppCaches` with async per-key semaphore stampede coalescing, bounded TTL-aware tag tracking (`MaxTrackedKeys = 50_000`, lock-free zero-allocation fast path on already-tracked hits), and distributed invalidation via `MerchelloCacheRefresher.ClearByTagPatterns(...)` (clears both global `^merchello:{domain}` and multi-store `^merchello:s:{storeId:N}:{domain}`). Keep `ResolvePrefixForTag` aligned when a tag differs from its prefix (`merchello-exchange-rates`, `shipping-quotes`, `merchello:tax`, `protocols`, `StoreDirectory`, `Markets`, `PriceLists`, `Translations`, `Catalog`, `Search`, `Redirects`, `Sitemap`). `MerchelloProviderCacheInvalidationHandler` refreshes `SearchProviderManager` ONLY on `ClearAll`, `"providers"`, or `"search-providers"` (never on `CacheTags.Search`, which fires on every product index update). `StoreDirectory`, `Translations`, and `StoreSettings` invalidations also clear `merchello:s:*:sitemap:` / `merchello:sitemap:`. `StoreDirectory` invalidation also clears `merchello:s:*:catalog:allowed-products` and `merchello:s:*:warehouses:allowed-warehouses`. `ClearAll` clears `^merchello:` and `^shipping-quote:`.

**Key prefixes (`Constants.CacheKeys` & `StoreCacheKeyHelper.BuildKey`):**
- `merchello:s:{storeId:N}:{domain}:{key}` (keeps `merchello:` first for distributed clearing)
- `merchello:exchange-rates:` (`merchello-exchange-rates`), `shipping-quote:` (`shipping-quotes`), `merchello:tax-rate:` (`merchello:tax`), `merchello:locality:` / `:regions:`, `merchello:products:google-shopping-taxonomy:`, `merchello:store-settings:` (30m TTL + negative caching), `merchello:{stores,markets,price-lists,translations,catalog,search,redirects,sitemap}:`, `merchello:product-feeds:`, `merchello:google-auto-discount:public-key`, `merchello:upsells:active`, `merchello:protocols:{agent-profile,capabilities,manifest,signing-keys}` (`protocols`)
- Session/request keys: `MerchelloCheckout_` (session), `HttpContext.Items` (`merchello:Basket`, `merchello:DisplayContext`, `merchello:ShippingLocation`, `merchello:CurrencyOverride`, `merchello:AvailableCountries`).

### Rate Limiting
- **ASP.NET Core Policies (`MerchelloBuilderExtensions.Host.cs`, `UmbracoPipelineFilter.PostRouting`, `429 TooManyRequests`):**
  - `"downloads"`: 30/min per `user:{name}` / `ip:{ip}`, queue 5 (`DownloadsController`, `StorefrontApiController` custom uploads).
  - `"ucp"`: 120/min per `ucp-ip:{ip}`, queue 10 (all 5 UCP + `WellKnown` controllers).
  - `"mcp-oauth"`: 60/min per `mcp-oauth-ip:{ip}`, queue 5 (`McpOAuthController`, `McpWellKnownController`).
- **Application-level (`IRateLimiter` / `AtomicRateLimiter`):** Singleton thread-safe bounded (`MaxBuckets = 50_000`) fixed-window per-key limiter across **30+** call sites: checkout (discount codes, shareable discount links `30/min/IP`, guest order lookup `15/15m/IP` + `5/15m/IP+order` & status view `60/min/IP`, sign-in IP+account, forgot/reset password, migrated customer account activation `20/min/IP` GET & `10/min/IP` POST on `CustomerAccountActivationController`, address lookup suggestions/resolve, capture-email/address, cart recovery/validate, unsubscribe, checkout log, shared gift-card `apply`/`check-balance` per-IP bucket + per-card 5-failure/15m PIN lockout, draft order links), storefront (catalog & search 120/min/IP on `StorefrontCatalogApiController`, product sitemap 120/min/IP on `ProductSitemapController`, Back-in-Stock waitlist `10/min` + `40/hr` subscribe & `20/min` unsubscribe per IP, custom upload min+hr, upsell events), payments (session creation 10/min/invoice, payment webhooks 60/min), fulfilment webhooks (120/min), and MCP (DCR 20/hr, per-credential RPM, daily tool quota). See [rate-limiting-v2.md](../future/rate-limiting-v2.md) for planned centralized middleware.
