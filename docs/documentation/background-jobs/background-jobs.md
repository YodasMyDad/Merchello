---
description: Inventory, schedules, clustered scheduling-node guards, configuration defaults, and monitoring behavior for all 32 Merchello hosted BackgroundService workers gated by HostedServiceRuntimeGate.
---

# Background Jobs

Merchello registers **32 hosted `BackgroundService` workers** in [`MerchelloBuilderExtensions.BackgroundJobs.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/DependencyInjection/MerchelloBuilderExtensions.BackgroundJobs.cs) (called from [`Startup.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Startup.cs)). All database-accessing workers gate execution through `HostedServiceRuntimeGate`—waiting for Umbraco `RuntimeLevel.Run` (plus an initial migration delay), restricting clustered execution to scheduling nodes (`ServerRole.Single` / `SchedulingPublisher`), skipping cycles during seed-data installation (`ISeedDataInstallationState.IsInstalling`), iterating active stores via `IStoreContext.BeginScope(...)` where store-scoped, and retrying transient SQLite lock contention.

## Clustered / Load-Balanced Execution Guard

`HostedServiceRuntimeGate.WaitForSchedulingNodeAsync()` and `ShouldExecuteTick()` inspect Umbraco's `IServerRoleAccessor`:

- **Scheduling nodes (`ServerRole.Single`, `ServerRole.SchedulingPublisher`):** Execute all scheduled database jobs normally.
- **Replicas (`ServerRole.Subscriber`, `ServerRole.Unknown`):** Stand by without duplicate cycles, re-checking every 10s so failover promotion activates jobs automatically without restarting.
- **`PresenceCleanupHostedService`** runs per node because SignalR editing presence is in-memory per host instance.

## Job Inventory (32 Workers)

| Job | Schedule / Interval | Config Section | Responsibility |
| --- | --- | --- | --- |
| `StartupRecoveryJob` | Once after `15s`; only when the database migrations failed at start-up: again after `15s` to `5m`, for up to an hour | — | Repeats Merchello's start-up steps after failed database migrations, for example because the database was locked or not reachable yet. After an hour it logs a critical error and stops; solve the cause and restart the site. On a normal start it does nothing |
| `OutboundDeliveryJob` | `DeliveryIntervalSeconds` (`10s`, min `5s`) | `Merchello:Webhooks`, `Merchello:Email` | Sends pending and retries failed emails, webhooks & UCP order events (isolated, at most 60s each per run); completes paid orders of AI agents that nobody completed, for example after a restart; purges expired delivery logs hourly |
| `FulfilmentPollingJob` | `PollingIntervalMinutes` (`15m`) | `Merchello:Fulfilment` | Polls 3PL providers for order/shipment status updates |
| `FulfilmentRetryJob` | Fixed `1m` | `Merchello:Fulfilment` | Retries failed 3PL order submissions with configured backoff |
| `FulfilmentCleanupJob` | Fixed `24h` | `Merchello:Fulfilment` | Purges expired `FulfilmentSyncLog` and `FulfilmentWebhookLog` rows |
| `AbandonedCheckoutDetectionJob` | `CheckIntervalMinutes` (`15m`) | Backoffice (**Store Settings → Checkout → Flow & Recovery**) | Marks abandoned carts, triggers 3-stage recovery emails, expires old tokens |
| `ProductFeedRefreshJob` | `RefreshIntervalHours` (`3h`) | `Merchello:ProductFeeds` | Rebuilds enabled Google Shopping (XML + Promotions), OpenAI (JSONL/JSON/CSV/TSV), and social catalog feeds (Meta, TikTok, Pinterest) |
| `ProductSyncWorkerJob` | `WorkerIntervalSeconds` (`10s`) | `Merchello:ProductSync` | Processes queued legacy Shopify CSV import/export runs, and ends runs whose server stopped. Its imports never run at the same time as those of `DataSyncWorkerJob` |
| `ProductSyncCleanupJob` | Fixed `24h` | `Merchello:ProductSync` | Purges expired product sync runs and CSV artifact files |
| `DataSyncWorkerJob` | Channel-signaled (fallback `10s`) | `Merchello:DataSync` | Processes queued universal DataSync multi-entity import/export runs (incl. AI-staged sessions) |
| `DataSyncCleanupJob` | Fixed `6h` (`5m` delay) | `Merchello:DataSync` | Purges expired DataSync sessions, completed runs, and CSV files, and removes values that older versions copied from import files into presets and runs. Runs on **every** server to delete unused files from its own disk; the database part runs on the scheduling server only |
| `McpMaintenanceJob` | Fixed `1h` (`2m` startup delay) | `Merchello:Mcp` | Expires stale pending AI proposals; purges expired OAuth requests/codes/grants/API keys and nulls completed proposal payloads >90d |
| `InvoiceReminderJob` | `CheckIntervalHours` (`24h`) | Backoffice (**Store Settings → General & Policies → Store & Currency**) | Dispatches due-soon (`InvoiceReminderNotification`) and overdue (`InvoiceOverdueNotification`) alerts |
| `UnfinishedOrderJob` | `5m` | None | Finishes paid orders when the site stopped just after the payment: sends the order emails and webhooks that are missing, sends the order to its fulfilment provider when that did not happen (also when a hold or a wait for stock had just ended), and for a subscription renewal also reserves the stock and submits the order. It also takes back or releases bought gift cards when the site stopped just after a refund, dispute or cancellation. It starts 15 minutes after the interruption. An order that was cancelled, refunded or changed by staff in the meantime is left alone, with a note on the order that says what to check |
| `UnpaidInvoiceExpirationJob` | `UnpaidInvoiceExpirationIntervalMinutes` (`15m`, min `5m`) | Backoffice (**Store Settings → Checkout → Flow & Recovery**) / `Merchello:Checkout` | Cancels unpaid, unconfirmed checkout ghost invoices older than `UnpaidInvoiceExpirationHours` (`24h`) and releases reserved stock *(Backoffice runtime settings take precedence per store over `Merchello:Checkout` defaults)* |
| `BasketCleanupJob` | `BasketCleanupIntervalHours` (`6h`) | `Merchello:Checkout` | Purges inactive anonymous baskets (`CustomerId == null`) older than `AnonymousBasketRetentionDays` (`30d`) with no active abandoned checkout or unpaid invoice |
| `CustomUploadCleanupJob` | Fixed `6h` (`10m` delay, `24h` orphan age) | *(none)* | Deletes unreferenced customer personalization uploads from `App_Data/Merchello/CustomUploads` |
| `GiftCardExpirationJob` | Fixed `1h` (`2m` delay, `7d` pre-expiry warning) | *(none)* | Expires overdue active gift cards per store and emits pre-expiry warning notifications. Also gives back gift card amounts that a failed checkout took and could not return, for example because the site stopped |
| `DraftOrderExpiryJob` | Fixed `15m` (`2m` delay) | *(none)* | Marks expired draft-order payment links per store and releases timed inventory holds |
| `ProductPublishingScheduleJob` | Fixed `1m` (`45s` delay) | *(none)* | Transitions scheduled products `Draft → Active` at `PublishAtUtc` and `Active → Archived` at `UnpublishAtUtc`, detects sale-window transitions, and updates search indexes, Smart Collections, and catalog/sitemap caches |
| `SmartCollectionReconciliationJob` | Fixed `15m` (`60s` delay) | *(none)* | Reconciles automated (Smart) product collection memberships in `merchelloProductRootCollections` (rolling `DateCreated` windows and out-of-band catalog/stock updates) |
| `BackInStockNotificationJob` | Signal-driven (`5s` debounce) + `2m` safety poll (`45s` delay) | *(none)* | Dispatches FIFO batched Back-in-Stock Waitlist restock emails across active stores whenever tracked stock or exploded bundle capacity transitions `<= 0 → > 0` |
| `ReviewInvitationJob` | Fixed `10m` (`45s` delay, batch `50`, max `3` attempts, or `6` with the reminder) | Backoffice (**Store Settings → Returns & Reviews → Product Reviews**) | Dispatches scheduled post-purchase review invitations and single follow-up reminders across active stores via the active `IReviewProvider`. Checks the order first and sends nothing for cancelled, refunded or returned orders |
| `ReviewPhotoCleanupJob` | Fixed `6h` (`11m` delay, `24h` orphan age) | *(none)* | Deletes unreferenced storefront review photo uploads from `App_Data/Merchello/ReviewPhotos`. Once, it also takes hidden camera data out of the photos in the media library that versions before 2.17.0 imported with reviews |
| `AuditTrailCleanupJob` | Fixed `24h` (`2m` delay) | `Merchello:AuditTrail` | Batch-purges `AuditTrailEntry` rows older than `RetentionDays` (`2555` default; `<= 0` disables cleanup) |
| `TaxTransactionRetryJob` | `5m` | None | Sends sales, changes, refunds and cancellations again that the tax provider did not record. Once an hour it also looks for paid sales that the provider was never told about ([details](../tax/tax-providers.md#when-the-provider-does-not-answer)) |
| `ExchangeRateRefreshJob` | `RefreshIntervalMinutes` (`60m`) | `Merchello:ExchangeRates` | Refreshes currency rates from active provider; publishes refresh/failure notifications |
| `DiscountStatusJob` | Fixed `1m` | *(none)* | Transitions discounts `Scheduled → Active → Expired` |
| `UpsellStatusJob` | Fixed `1m` status / `1h` cleanup | `Merchello:Upsells` | Transitions upsell rules `Scheduled → Active → Expired`, releases orders held by an expired post-purchase window (other holds stay), purges old `UpsellEvent` rows |
| `EmailAttachmentCleanupJob` | Fixed `6h` | `Merchello:Email` | Deletes email attachment temp folders of emails that are no longer waiting, past `AttachmentRetentionHours` (`72h`) |
| `UcpSigningKeyRotationJob` | Fixed `24h` check (`2m` delay) | `Merchello:Protocols:Ucp` | Rotates UCP ES256 signing keys per policy and prunes expired `ProtocolIdempotencyRecord` and `ProtocolSession` rows |
| `PresenceCleanupHostedService` | Fixed `30s` (`45s` max age) | *(none)* | Sweeps stale in-memory SignalR backoffice editing-presence records and broadcasts updates |

## Configuration Defaults

Infrastructure worker settings live in `appsettings.json` (configuring any retry-delay array replaces the default array rather than appending):

```json
{
  "Merchello": {
    "Webhooks": {
      "DeliveryIntervalSeconds": 10,
      "MaxRetries": 5,
      "RetryDelaysSeconds": [60, 300, 900, 3600, 14400],
      "DeliveryLogRetentionDays": 30,
      "CircuitBreakerFailureThreshold": 10
    },
    "Email": {
      "MaxRetries": 3,
      "RetryDelaysSeconds": [60, 300, 900],
      "DeliveryRetentionDays": 30,
      "AttachmentRetentionHours": 72
    },
    "Fulfilment": {
      "PollingIntervalMinutes": 15,
      "MaxRetryAttempts": 5,
      "RetryDelaysMinutes": [5, 15, 30, 60, 120],
      "SyncLogRetentionDays": 30,
      "WebhookLogRetentionDays": 7
    },
    "ProductFeeds": {
      "AutoRefreshEnabled": true,
      "RefreshIntervalHours": 3
    },
    "ProductSync": {
      "WorkerIntervalSeconds": 10,
      "StaleRunTimeoutMinutes": 10,
      "RunRetentionDays": 90,
      "ArtifactRetentionDays": 30
    },
    "DataSync": {
      "WorkerIntervalSeconds": 10,
      "StaleRunTimeoutMinutes": 10,
      "SessionRetentionHours": 48,
      "RunRetentionDays": 90,
      "ArtifactRetentionDays": 30
    },
    "Checkout": {
      "UnpaidInvoiceExpirationHours": 24,
      "UnpaidInvoiceExpirationIntervalMinutes": 15,
      "AnonymousBasketRetentionDays": 30,
      "BasketCleanupIntervalHours": 6
    },
    "ExchangeRates": { "RefreshIntervalMinutes": 60 },
    "Upsells": { "EventRetentionDays": 90 },
    "AuditTrail": { "RetentionDays": 2555 },
    "Protocols": { "Ucp": { "SigningKeyRotationDays": 90 } }
  }
}
```

Merchant-facing job schedules are configured in Backoffice (**Merchello → Store Settings**, persisted in `MerchelloStore`):

- **Abandoned Checkout (`Checkout → Flow & Recovery` tab):** `CheckIntervalMinutes` (`15`), `AbandonmentThresholdHours` (`1.0`), `FirstEmailDelayHours` (`1`), `ReminderEmailDelayHours` (`24`), `FinalEmailDelayHours` (`48`), `MaxRecoveryEmails` (`3`), `RecoveryExpiryDays` (`30`). Only `Merchello:AbandonedCheckout:RecoveryUrlBase` (`"/checkout/recover"`) stays in `appsettings.json`.
- **Unpaid Invoice Expiration (`Checkout → Flow & Recovery` tab):** Per-store runtime `UnpaidInvoiceExpirationHours` and `UnpaidInvoiceExpirationIntervalMinutes` override the `Merchello:Checkout` defaults in `appsettings.json`.
- **Invoice Reminders (`Store & Currency` tab):** `CheckIntervalHours` (`24`), `ReminderDaysBeforeDue` (`7`), `OverdueReminderIntervalDays` (`7`), `MaxOverdueReminders` (`3`).
- **Product Review Invitations (`Product Reviews` tab):** `Enabled` (`true`), `EnableReviewInvitations` (`false`), `InvitationTrigger` (`ShipmentCreated`), `InvitationDelayDays` (`7`), `SendReminderEmail` (`true`), `ReminderDelayDays` (`7`), `RequireMarketingConsent` (`false`).

### Archived Stores

Jobs that finish business go on for an archived store: `OutboundDeliveryJob`, `FulfilmentPollingJob`, `FulfilmentRetryJob`, `UnfinishedOrderJob`, `UnpaidInvoiceExpirationJob`, `DraftOrderExpiryJob`, `TaxTransactionRetryJob`, `ExchangeRateRefreshJob`, and the release of held orders in `UpsellStatusJob`. Feeds, discounts, reminders, review invitations, abandoned cart and back-in-stock emails run for active stores only.

### Key Toggles & Monitoring

- Set `Checkout:UnpaidInvoiceExpirationHours` = `0`, `Checkout:AnonymousBasketRetentionDays` = `0`, `AuditTrail:RetentionDays` = `0`, or `ProductFeeds:AutoRefreshEnabled` = `false` to disable those jobs. Setting `Protocols:Ucp:SigningKeyRotationDays` = `0` disables automatic ES256 signing-key rotation only — the daily housekeeping sweep in `UcpSigningKeyRotationJob` still runs to prune expired `ProtocolSession` and `ProtocolIdempotencyRecord` rows.
- `Merchello:AbandonedCheckout` (and legacy `Checkout:AbandonedCart`) / `Merchello:Invoices:Reminders` in `appsettings.json` only bootstrap initial defaults before Backoffice settings are saved (`StoreConfigurationHealthCheck` warns if lingering afterward).
- Jobs log via `ILogger` (`Information` on startup/activity, `Error` per failed cycle without stopping the hosted service); alert on recurring `Error` logs from `Merchello.*`.

## Related Topics

- [Fulfilment System](../fulfilment/fulfilment-overview.md) | [Email System](../email/email-overview.md) | [Outbound Webhooks](../webhooks/webhooks-overview.md) | [Product Feeds](../product-feeds/product-feeds-overview.md)
- [Umbraco EF Core Notes](../advanced/umbraco-ef-core.md) | [Internal Events & Jobs Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/events-jobs-caching.md)
