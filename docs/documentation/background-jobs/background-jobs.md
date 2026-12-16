---
description: Inventory, schedules, clustered scheduling-node guards, configuration defaults, and monitoring behavior for all 24 Merchello hosted BackgroundService workers gated by HostedServiceRuntimeGate.
---

# Background Jobs

Merchello registers **24 hosted `BackgroundService` workers** in [`MerchelloBuilderExtensions.BackgroundJobs.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/DependencyInjection/MerchelloBuilderExtensions.BackgroundJobs.cs) (called from [`Startup.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Startup.cs)). All database-accessing workers gate execution through `HostedServiceRuntimeGate`—waiting for Umbraco `RuntimeLevel.Run` (plus an initial migration delay), restricting clustered execution to scheduling nodes (`ServerRole.Single` / `SchedulingPublisher`), skipping cycles during seed-data installation (`ISeedDataInstallationState.IsInstalling`), iterating active stores via `IStoreContext.BeginScope(...)` where store-scoped, and retrying transient SQLite lock contention.

## Clustered / Load-Balanced Execution Guard

`HostedServiceRuntimeGate.WaitForSchedulingNodeAsync()` and `ShouldExecuteTick()` inspect Umbraco's `IServerRoleAccessor`:

- **Scheduling nodes (`ServerRole.Single`, `ServerRole.SchedulingPublisher`):** Execute all scheduled database jobs normally.
- **Replicas (`ServerRole.Subscriber`, `ServerRole.Unknown`):** Stand by without duplicate cycles, re-checking every 10s so failover promotion activates jobs automatically without restarting.
- **`PresenceCleanupHostedService`** runs per node because SignalR editing presence is in-memory per host instance.

## Job Inventory (24 Workers)

| Job | Schedule / Interval | Config Section | Responsibility |
| --- | --- | --- | --- |
| `OutboundDeliveryJob` | `DeliveryIntervalSeconds` (`10s`, min `5s`) | `Merchello:Webhooks`, `Merchello:Email` | Retries pending/retrying webhooks & emails (isolated); purges expired delivery logs hourly |
| `FulfilmentPollingJob` | `PollingIntervalMinutes` (`15m`) | `Merchello:Fulfilment` | Polls 3PL providers for order/shipment status updates |
| `FulfilmentRetryJob` | Fixed `1m` | `Merchello:Fulfilment` | Retries failed 3PL order submissions with configured backoff |
| `FulfilmentCleanupJob` | Fixed `24h` | `Merchello:Fulfilment` | Purges expired `FulfilmentSyncLog` and `FulfilmentWebhookLog` rows |
| `AbandonedCheckoutDetectionJob` | `CheckIntervalMinutes` (`15m`) | Backoffice (**Store Settings > Checkout**) | Marks abandoned carts, triggers 3-stage recovery emails, expires old tokens |
| `ProductFeedRefreshJob` | `RefreshIntervalHours` (`3h`) | `Merchello:ProductFeeds` | Rebuilds enabled Google Shopping (XML + Promotions) and OpenAI (JSONL/JSON/CSV/TSV) feeds |
| `ProductSyncWorkerJob` | `WorkerIntervalSeconds` (`10s`) | `Merchello:ProductSync` | Processes queued legacy Shopify CSV import/export runs |
| `ProductSyncCleanupJob` | Fixed `24h` | `Merchello:ProductSync` | Purges expired product sync runs and CSV artifact files |
| `DataSyncWorkerJob` | Channel-signaled (fallback `10s`) | `Merchello:DataSync` | Processes queued universal DataSync multi-entity import/export runs (incl. AI-staged sessions) |
| `DataSyncCleanupJob` | Fixed `24h` | `Merchello:DataSync` | Purges expired DataSync sessions, completed runs, and temporary CSV artifacts |
| `McpMaintenanceJob` | Fixed `1h` (`2m` startup delay) | `Merchello:Mcp` | Expires stale pending AI proposals; purges expired OAuth requests/codes/grants/API keys and nulls completed proposal payloads >90d |
| `InvoiceReminderJob` | `CheckIntervalHours` (`24h`) | Backoffice (**Store Settings > Store**) | Dispatches due-soon (`InvoiceReminderNotification`) and overdue (`InvoiceOverdueNotification`) alerts |
| `UnpaidInvoiceExpirationJob` | `UnpaidInvoiceExpirationIntervalMinutes` (`15m`) | `Merchello:Checkout` | Cancels unpaid, unconfirmed checkout ghost invoices older than `UnpaidInvoiceExpirationHours` (`24h`) and releases reserved stock |
| `BasketCleanupJob` | `BasketCleanupIntervalHours` (`6h`) | `Merchello:Checkout` | Purges inactive anonymous baskets (`CustomerId == null`) older than `AnonymousBasketRetentionDays` (`30d`) with no active abandoned checkout or unpaid invoice |
| `CustomUploadCleanupJob` | Fixed `6h` (`10m` delay, `24h` orphan age) | *(none)* | Deletes unreferenced customer personalization uploads from `App_Data/Merchello/CustomUploads` |
| `GiftCardExpirationJob` | Fixed `1h` (`2m` delay, `7d` pre-expiry warning) | *(none)* | Expires overdue active gift cards per store and emits pre-expiry warning notifications |
| `DraftOrderExpiryJob` | Fixed `15m` (`2m` delay) | *(none)* | Marks expired draft-order payment links per store and releases timed inventory holds |
| `ProductPublishingScheduleJob` | Fixed `1m` (`45s` delay) | *(none)* | Transitions scheduled products `Draft → Active` at `PublishAtUtc` and `Active → Archived` at `UnpublishAtUtc`, updating search indexes and catalog cache |
| `SmartCollectionReconciliationJob` | Fixed `15m` (`60s` delay) | *(none)* | Reconciles automated (Smart) product collection memberships in `merchelloProductRootCollections` (rolling `DateCreated` windows and out-of-band catalog/stock updates) |
| `ExchangeRateRefreshJob` | `RefreshIntervalMinutes` (`60m`) | `Merchello:ExchangeRates` | Refreshes currency rates from active provider; publishes refresh/failure notifications |
| `DiscountStatusJob` | Fixed `1m` | *(none)* | Transitions discounts `Scheduled → Active → Expired` |
| `UpsellStatusJob` | Fixed `1m` status / `1h` cleanup | `Merchello:Upsells` | Transitions upsell rules `Scheduled → Active → Expired`, releases expired post-purchase `OnHold` orders, purges old `UpsellEvent` rows |
| `EmailAttachmentCleanupJob` | Fixed `6h` | `Merchello:Email` | Deletes orphaned email attachment temp folders past `AttachmentRetentionHours` (`72h`) |
| `UcpSigningKeyRotationJob` | Fixed `24h` check | `Merchello:Protocols:Ucp` | Rotates UCP ES256 signing keys per policy and prunes expired `ProtocolIdempotencyRecord` and `ProtocolSession` rows |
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
      "DeliveryLogRetentionDays": 30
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
      "StaleRunTimeoutMinutes": 60,
      "RunRetentionDays": 90,
      "ArtifactRetentionDays": 30
    },
    "DataSync": {
      "WorkerIntervalSeconds": 10,
      "StaleRunTimeoutMinutes": 120,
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
    "Protocols": { "Ucp": { "SigningKeyRotationDays": 90 } }
  }
}
```

Merchant-facing job schedules are configured in Backoffice (**Merchello > Store Settings**, persisted in `MerchelloStore`):

- **Abandoned Checkout (`Checkout` tab):** `CheckIntervalMinutes` (`15`), `AbandonmentThresholdHours` (`1.0`), `FirstEmailDelayHours` (`1`), `ReminderEmailDelayHours` (`24`), `FinalEmailDelayHours` (`48`), `MaxRecoveryEmails` (`3`), `RecoveryExpiryDays` (`30`). Only `Merchello:AbandonedCheckout:RecoveryUrlBase` (`"/checkout/recover"`) stays in `appsettings.json`.
- **Invoice Reminders (`Store` tab):** `CheckIntervalHours` (`24`), `ReminderDaysBeforeDue` (`7`), `OverdueReminderIntervalDays` (`7`), `MaxOverdueReminders` (`3`).

### Key Toggles & Monitoring

- Set `Checkout:UnpaidInvoiceExpirationHours` = `0`, `Checkout:AnonymousBasketRetentionDays` = `0`, `ProductFeeds:AutoRefreshEnabled` = `false`, or `Protocols:Ucp:SigningKeyRotationDays` = `0` to disable those jobs.
- `Merchello:AbandonedCheckout` (and legacy `Checkout:AbandonedCart`) / `Merchello:Invoices:Reminders` in `appsettings.json` only bootstrap initial defaults before Backoffice settings are saved (`StoreConfigurationHealthCheck` warns if lingering afterward).
- Jobs log via `ILogger` (`Information` on startup/activity, `Error` per failed cycle without stopping the hosted service); alert on recurring `Error` logs from `Merchello.*`.

## Related Topics

- [Fulfilment System](../fulfilment/fulfilment-overview.md) | [Email System](../email/email-overview.md) | [Outbound Webhooks](../webhooks/webhooks-overview.md) | [Product Feeds](../product-feeds/product-feeds-overview.md)
- [Umbraco EF Core Notes](../advanced/umbraco-ef-core.md) | [Internal Events & Jobs Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/events-jobs-caching.md)
