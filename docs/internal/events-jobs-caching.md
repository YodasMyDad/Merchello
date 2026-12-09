# Events, Background Jobs, Caching, and Outbound Delivery

Verified against `Startup.cs`, `src/Merchello/DependencyInjection/MerchelloBuilderExtensions.*.cs`, `Constants.cs`, `src/Merchello.Core/Notifications/`, and hosted services.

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
| 1000 | *(default)* | Default business logic; Umbraco startup/security/cache handlers (`RunMerchMigration`, `EnsureBuiltInPaymentProvidersHandler`, `EnsureAdminSectionAccessHandler`, `EnsureMerchelloPermissionsHandler`, `MerchelloUserGroupPrivilegeGuardHandler`, `InitializeMerchelloDataTypesHandler`, `LogStoreConfigurationDiagnosticsHandler`, `MerchelloProviderCacheInvalidationHandler`) |
| 1500 | `DigitalProductPaymentHandler` | `PaymentCreatedNotification` (creates download links, auto-completes digital-only orders) |
| 1500 | `AbandonedCheckoutConversionHandler` | `PaymentCreatedNotification`, `InvoiceSavedNotification` (deletes never-abandoned Active rows; converts genuinely abandoned checkout and suppresses sibling open carts) |
| 1500 | `DraftOrderCheckoutCompletionHandler` | `PaymentCreatedNotification`, `PaymentCapturedNotification` (completes linked `DraftOrder` and revokes payment link token when `/checkout/draft/{token}` invoice settles) |
| 1550 | `SubscriptionCheckoutHandler` | `PaymentCreatedNotification`, `PaymentCapturedNotification` (idempotently provisions `Subscription` records for invoices containing recurring subscription line items) |
| 1600 | `PaymentDisputeOrderHoldHandler` | `PaymentDisputeOpenedNotification` (places unshipped orders `Pending`/`ReadyToFulfill`/`Processing` into `OnHold`) |
| 1700 | `PaymentPostPurchaseHandler` | `PaymentCreatedNotification` (initializes post-purchase upsell hold window before fulfilment submission) |
| 1800 | `FulfilmentOrderSubmissionHandler` | `PaymentCreatedNotification` (submits to 3PL / Supplier Direct per trigger policy) |
| 1800 | `FulfilmentHoldReleaseHandler` | `OrderStatusChangedNotification` (submits paid orders when transitioning `OnHold → ReadyToFulfill`) |
| 1800 | `FulfilmentCancellationHandler` | `OrderStatusChangedNotification` (cancels at 3PL) |
| 1900 | `FulfilmentAutoShipmentHandler` | `FulfilmentSubmittedNotification` (creates preparing shipment for internal/Supplier Direct providers) |
| 1900 | `PaymentLinkLifecycleHandler` | `InvoiceCancelledNotification`, `PaymentCreatedNotification` (deactivates provider payment links when cancelled or paid in full) |
| 2000 | `InvoiceTimelineHandler` | `OrderStatusChangedNotification`, `ShipmentCreatedNotification`, `PaymentCreatedNotification`, `PaymentCapturedNotification`, `PaymentVoidedNotification`, `PaymentRefundedNotification`, `PaymentFailedNotification`, `PaymentDisputeOpenedNotification`, `PaymentDisputeResolvedNotification` |
| 2000 | `FulfilmentTimelineHandler` | `FulfilmentSubmittedNotification`, `FulfilmentSubmissionFailedNotification`, `FulfilmentSubmissionAttemptFailedNotification` |
| 2050 | `UpsellEmailEnrichmentHandler` | `OrderCreatedNotification`, `InvoiceSavedNotification`, `PaymentCreatedNotification` (attaches upsell recommendations to email context) |
| 2100 | `EmailNotificationHandler` | 26 notifications across 30 topics (Orders, Invoices, Payments incl. `PaymentFailedNotification`/`PaymentCapturedNotification`, Customers, Shipments, LowStock, Checkout/Abandoned, Digital, SupplierOrder); attempts bounded inline dispatch after queueing; fault-tolerant (catches/logs, never rethrows) |
| 2200 | `WebhookNotificationHandler` | 56 topics across 14 categories (incl. gift cards, draft orders, subscriptions, custom order statuses, `customer.merged`, and zero-PII `customer.erased`); fault-tolerant (catches/logs, never rethrows) |
| 2200 | `UpsellConversionHandler` | `OrderCreatedNotification` (attributes upsell conversions from impressions) |
| 2250 | `AutoAddRemovalTracker` | `BasketItemRemovedNotification` (prevents re-adding customer-removed auto-add upsells; runs before `AutoAddUpsellHandler`) |
| 2250 | `MerchelloAutomateNotificationBridgeHandler` | Optional `Umbraco.Community.Merchello.Automate` package — bridges domain notifications to Umbraco's `IEventAggregator` (36 store-aware Automate triggers); short-circuits on `!Enabled`, `ISeedDataInstallationState.IsInstalling`, `MerchelloAutomateRecursionContext.IsSuppressed`, or `!ITriggerSubscriptionRegistry.HasSubscribersAsync`; fault-tolerant (catches/logs, never rethrows) |
| 2300 | `AutoAddUpsellHandler` | `BasketItemAddedNotification`, `BasketItemQuantityChangedNotification`, `BasketItemRemovedNotification` (auto-adds configured upsell items and removes orphaned triggers) |
| 3000 | `UcpOrderWebhookHandler` | `OrderStatusChangedNotification`, `ShipmentCreatedNotification`, `ShipmentStatusChangedNotification`, `ShipmentSavedNotification`, `PaymentRefundedNotification` (signed UCP agent webhooks) |

### Notification Inventory (168 Domain Classes + 3 Base Classes)
Standard 6-event CRUD (`Creating✓`/`Created`, `Saving✓`/`Saved`, `Deleting✓`/`Deleted`; `✓` = cancelable):
- **Full CRUD (6):** `Product`, `Customer` (+`PasswordResetRequested`, `CustomersMerging✓`/`CustomersMerged`, `CustomerDataExporting✓`/`CustomerDataExported`, `CustomerErasing✓`/`CustomerErased` — erasure notifications carry zero original PII and intentionally skip `CustomerSaved`/`CustomerDeleted`), `CustomerSegment`, `Discount` (+`StatusChanging✓`/`Changed`), `UpsellRule` (+`StatusChanging✓`/`Changed`), `Supplier`, `Warehouse`, `TaxGroup`, `ShippingTaxOverride`, `ShippingOption`.
- **Subset CRUD:** `Invoice` (`Saving✓`/`Saved`, `Deleting✓`/`Deleted`, `Cancelling✓`/`Cancelled`, `Reminder`, `Overdue`, `InvoiceAggregateChangedNotification`), `Order` (`Creating✓`/`Created`, `Saving✓`/`Saved`, `StatusChanging✓`/`Changed`), `Shipment` (`Creating✓`/`Created`, `Saving✓`/`Saved`, `StatusChanging✓`/`Changed`), `Payment` (`Creating✓`/`Created`, `Capturing✓`/`Captured`, `Voiding✓`/`Voided`, `Refunding✓`/`Refunded`, `Failed`, `DisputeOpened`, `DisputeResolved`), `SavedPaymentMethod` (`Creating✓`/`Created`, `Deleting✓`/`Deleted`).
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
- `ShipmentCreatedNotification` → `shipment.created` always and `shipment.preparing` only when `Status == ShipmentStatus.Preparing` (and `shipment.created` webhook); `ShipmentStatusChangedNotification` → `shipment.shipped` / `shipment.delivered` / `shipment.cancelled` emails and `shipment.status_changed` webhook.
- `PaymentCreatedNotification` → `payment.created` & `invoice.paid` emails and `invoice.paid` webhook; `PaymentCapturedNotification` → `invoice.paid` email; `PaymentFailedNotification` → `payment.failed` email; `PaymentRefundedNotification` → `payment.refunded` & `invoice.refunded` emails and `invoice.refunded` webhook.

### Webhooks (`IWebhookService`, `IWebhookDispatcher`, `IWebhookTopicRegistry`)
- **Flow:** `Notification → WebhookNotificationHandler (2200) → QueueDeliveryAsync() → persist all OutboundDelivery(Pending) rows → bounded inline dispatch (5s shared budget; requeues to Pending without burning an attempt if subscriber timeout > 5s) → atomic claim (Pending/Retrying → Sending) → SendAsync() → Succeeded / Retrying / Failed (test.ping) / Abandoned`.
- **Topics:** 56 subscription topics (`Constants.WebhookTopics`, incl. gift cards, draft orders, subscriptions, custom order statuses, `customer.merged`, and zero-PII `customer.erased`, each with a JSON `SamplePayload`); `test.ping` is internal-only.
- **Auth & Headers:** `HmacSha256` (default, `X-Merchello-Hmac-SHA256`), `HmacSha512`, `BearerToken`, `ApiKey`, `BasicAuth`, `None`. Missing/undecryptable signing secrets or auth credentials fail closed without sending unsigned requests. `Secret`, `AuthHeaderValue`, and custom `Headers` values are encrypted at rest via `IProviderSettingsProtector` (`dp::v1::`) with transparent plaintext read fallback. `POST /umbraco/api/v1/webhooks` returns plaintext `Secret` once on creation (and Backoffice creation modal displays it once); `POST /webhooks/{id}/regenerate-secret` returns a rotated secret once; subsequent `GET`/`PUT` responses omit `Secret` (`HasAuthHeaderValue` signals stored credentials). Reserved headers (`Host`, `Content-Length`, `Transfer-Encoding`, `Content-Type`, `X-Merchello-*`) and CRLF chars are rejected; `OutboundDelivery.RequestHeaders` records sent headers with auth/custom values redacted as `[REDACTED]`.
- **Reliability:** Missing subscription → terminal `Abandoned` (non-throwing); deleting a subscription immediately abandons its `Pending`/`Retrying` deliveries. Stale `Sending` rows auto-requeue after max timeout + grace. Named `Webhooks` `HttpClient` uses `Timeout.InfiniteTimeSpan` + `UrlSecurityValidator.CreateSafeSocketsHttpHandler()` (`AllowAutoRedirect = false`) with per-subscription linked `CancellationToken`. Non-2xx responses populate `ErrorMessage` (with explicit no-redirect hint on 3xx) and honor `Retry-After` on `429`/`503`. Manual `test.ping` failures mark terminal `Failed` (no background retry). Payloads exceeding `Webhooks:MaxPayloadSizeBytes` are rejected as terminal `Abandoned`. `OutboundDeliveryJob` isolates webhook vs email retry errors and throttles log cleanup to hourly.
- **UI/API delivery status filter:** `GET /umbraco/api/v1/webhooks/{id}/deliveries?statuses=Pending&statuses=Sending&statuses=Retrying` (or single `?status=`). UI tabs: `Failed` = `Failed + Abandoned`, `Pending` = `Pending + Sending + Retrying`. `GET`/`POST retry` delivery endpoints strictly enforce `DeliveryType == Webhook` (`404` on email deliveries, `409 Conflict` if `Sending`).

### Email (`IEmailService`, `IEmailConfigurationService`, `IEmailTopicRegistry`, `IEmailStarterPresetsService`)
- **Flow:** `Notification → EmailNotificationHandler (2100) → GetEnabledByTopicAsync() → QueueDeliveryAsync() → TryDeliverInlineAsync() (5s budget) → OutboundDeliveryJob → DeliverAsync() → Umbraco IEmailSender`.
- **Topics:** 30 topics across 9 categories (`Constants.EmailTopics`), backed by 20 built-in compiled RCL MJML templates and one-click starter config seeding.
- **Rendering, Sender & Retry:** Razor views (`/Views/Emails/{0}.cshtml` first for host overrides, then `/App_Plugins/Merchello/Views/Emails/{0}.cshtml`) + MJML (`IMjmlCompiler`, fail-closed) + `{{token}}` / `{{token | fallback}}` resolution (`IEmailTokenResolver`, depth 4) + `IEmailAttachmentResolver`. Sender resolves `FromExpression` → `DefaultFromAddress`/`DefaultFromName` → `Store.Email` → `null`; Reply-To resolves `ReplyToExpression` → `DefaultReplyToAddress`. Queue-time address/token validation or template render failure marks entry `Failed` immediately (incrementing `TotalFailed`); send failures move to `Retrying` until `Email:MaxRetries`, then `Failed`; stale `Sending` rows (>10m) auto-recover; sensitive topics (`customer.password_reset`, `digital.delivered`) redact `EmailBody` post-send. Cleanup uses `Email:DeliveryRetentionDays` and excludes active (`Pending`, `Retrying`, `Sending`) rows.

## 3. Background Jobs (24 Hosted `BackgroundService` Workers in `MerchelloBuilderExtensions.BackgroundJobs.cs`)

All DB-accessing jobs MUST follow the `HostedServiceRuntimeGate` pattern (including Umbraco scheduling-node guards `WaitForSchedulingNodeAsync` / `ShouldExecuteTick` via `IServerRoleAccessor` and active-store iteration via `IStoreContext.BeginScope(...)`; see [ef-core-and-migrations.md](ef-core-and-migrations.md)).

| Job | Location | Responsibility |
| --- | --- | --- |
| `ExchangeRateRefreshJob` | `ExchangeRates/Services/` | Refreshes exchange rates on schedule; publishes refreshed/failed notifications |
| `DiscountStatusJob` | `Discounts/Services/` | Transitions `Scheduled → Active → Expired` discounts |
| `UpsellStatusJob` | `Upsells/Services/` | Transitions `Scheduled → Active → Expired` upsell rules, releases expired post-purchase `OnHold` orders, and cleans up old `UpsellEvent` rows |
| `OutboundDeliveryJob` | `Webhooks/Services/` | Processes webhook & email retry queues; purges expired completed/abandoned logs |
| `UcpSigningKeyRotationJob` | `Protocols/Webhooks/` | Rotates UCP ES256 webhook signing keys per policy |
| `InvoiceReminderJob` | `Accounting/Services/` | Dispatches due-soon (`InvoiceReminderNotification`) and overdue (`InvoiceOverdueNotification`) notices |
| `UnpaidInvoiceExpirationJob` | `Accounting/Services/` | Expires stale unpaid pre-payment checkout ghost invoices (`Checkout:UnpaidInvoiceExpirationHours`, default 24h) and releases reserved stock |
| `AbandonedCheckoutDetectionJob` | `Checkout/Services/` | Marks abandoned carts, sends 3-stage recovery email sequence, expires old records |
| `BasketCleanupJob` | `Checkout/Services/` | Purges inactive anonymous baskets (`CustomerId == null`) older than `Checkout:AnonymousBasketRetentionDays` (default 30d) without active abandoned checkouts or unpaid invoices |
| `FulfilmentRetryJob` | `Fulfilment/Services/` | Retries failed 3PL order submissions |
| `FulfilmentPollingJob` | `Fulfilment/Services/` | Polls 3PL providers for order/shipment status updates |
| `FulfilmentCleanupJob` | `Fulfilment/Services/` | Purges old `FulfilmentSyncLog` / `FulfilmentWebhookLog` records |
| `EmailAttachmentCleanupJob` | `Email/Services/` | Deletes orphaned temporary email attachment files |
| `CustomUploadCleanupJob` | `Checkout/Services/` | Purges orphaned custom line-item uploads under `App_Data/Merchello/CustomUploads` no longer referenced by baskets or line items |
| `ProductFeedRefreshJob` | `ProductFeeds/Services/` | Rebuilds enabled Google Shopping (XML + Promotions) and OpenAI (JSONL/JSON/CSV/TSV) product feed artifacts |
| `ProductSyncWorkerJob` | `ProductSync/Services/` | Executes queued CSV product import/export runs |
| `ProductSyncCleanupJob` | `ProductSync/Services/` | Cleans up expired product sync runs and stored CSV artifacts |
| `DataSyncWorkerJob` | `DataSync/Services/` | Executes queued universal DataSync import/export sessions |
| `DataSyncCleanupJob` | `DataSync/Services/` | Cleans up expired DataSync sessions and temporary payload files |
| `McpMaintenanceJob` | `Mcp/Services/` | Expires stale MCP OAuth requests/codes/proposals and purges expired/revoked MCP grants, API keys, and historical proposals |
| `GiftCardExpirationJob` | `GiftCards/Services/` | Marks past-expiry active gift cards `Expired` and emits expiring-soon notifications |
| `DraftOrderExpiryJob` | `DraftOrders/Services/` | Expires timed draft-order payment links and releases expired draft inventory holds |
| `ProductPublishingScheduleJob` | `Products/Services/` | Promotes `Scheduled` products at `PublishAtUtc` and archives products past `UnpublishAtUtc` |
| `PresenceCleanupHostedService` | `Merchello/Presence/Services/` | Sweeps stale SignalR backoffice editing-presence entries |

## 4. Caching & Rate Limiting

### Distributed Caching (`ICacheService` + `MerchelloCacheRefresher`)
Wraps Umbraco `AppCaches` with `GetOrCreateAsync(key, factory, ttl, tags)` (async per-key semaphore stampede coalescing; no sync-over-async), bounded TTL-aware tag tracking (`MaxTrackedKeys = 50_000`), `RemoveAsync(key)`, `RemoveByTagAsync(tag)`, and distributed invalidation via `MerchelloCacheRefresher` + `DistributedCache`. Both `MerchelloCacheRefresher` and local `CacheService.RemoveByTagAsync` call `MerchelloCacheRefresher.ClearByTagPatterns(...)`, which clears both global (`^merchello:{domain}`) and multi-store partitioned (`^merchello:s:{storeId:N}:{domain}`) entries for every `merchello:*` tag and mapped prefix (`ResolvePrefixForTag` maps mismatched tags like `merchello-exchange-rates`, `shipping-quotes`, `merchello:tax`, `protocols`, and `StoreDirectory` / `Markets` / `PriceLists` / `Translations` / `Catalog` / `Search`). `StoreDirectory` invalidation also clears per-store catalog/warehouse allow-lists (`merchello:s:*:catalog:allowed-products`, `merchello:s:*:warehouses:allowed-warehouses`). `ClearAll` clears both `^merchello:` and `^shipping-quote:`.

**Verified keys & prefixes (`Constants.CacheKeys` & services):**
- `merchello:exchange-rates:` (tag `merchello-exchange-rates`, mapped via `ResolvePrefixForTag`)
- `shipping-quote:` (tag `shipping-quotes`, mapped via `ResolvePrefixForTag`; invalidated by `ShippingProviderManager` on save/delete/toggle/reorder)
- `merchello:locality:` / `merchello:locality:regions:` (tag `merchello:locality:`)
- `merchello:tax-rate:` (tag `merchello:tax`, mapped via `ResolvePrefixForTag`)
- `merchello:products:google-shopping-taxonomy:` (tag `merchello:products:google-shopping-taxonomy`)
- `merchello:store-settings:` (tag `merchello:store-settings`, 30m TTL with negative caching via `[NotMapped] IsPersistedInDatabase`)
- `merchello:stores:`, `merchello:markets:`, `merchello:price-lists:`, `merchello:translations:`, `merchello:catalog:`, `merchello:search:` (tags `StoreDirectory`, `Markets`, `PriceLists`, `Translations`, `Catalog`, `Search`)
- `merchello:s:{storeId:N}:{domain}:{key}` (`StoreCacheKeyHelper.BuildKey` multi-store partitioned keys, keeping `merchello:` first)
- `merchello:product-feeds:`, `merchello:google-auto-discount:public-key`, `merchello:upsells:active`
- `merchello:protocols:{agent-profile,capabilities,manifest,signing-keys}` (tag `protocols`, mapped via `ResolvePrefixForTag`)
- `MerchelloCheckout_` (checkout session prefix) and per-request `HttpContext.Items` keys (`merchello:Basket`, `merchello:DisplayContext`, `merchello:ShippingLocation`, `merchello:CurrencyOverride`, `merchello:AvailableCountries`, etc.)

### Rate Limiting
- **ASP.NET Core Rate Limiter (`MerchelloBuilderExtensions.Host.cs`):** Partitioned fixed-window `"downloads"` policy (30 req/min per user/IP, queue 5, oldest-first, `429 TooManyRequests`) and `"ucp"` policy (120 req/min per remote IP `ucp-ip:{ip}`, queue 10) mounted in `UmbracoPipelineFilter.PostRouting`.
- **Application-level (`IRateLimiter` / `AtomicRateLimiter`):** Singleton thread-safe bounded (`MaxBuckets = 50_000`) fixed-window per-key rate limiter used across 16 built-in call sites (checkout discount codes, sign-in IP+account, forgot-password, reset-token validation, password reset, address lookup suggestions & resolve, API/browser cart recovery & validation, checkout client log, upsell events, payment session creation, payment webhooks via `IWebhookSecurityService` at 60/min, fulfilment webhooks via `FulfilmentWebhookController` at 120/min, and per-credential MCP requests in `McpRequestAuthenticator`). See [rate-limiting-v2.md](../future/rate-limiting-v2.md) for planned centralized middleware.
