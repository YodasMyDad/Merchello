---
description: Inventory, schedules, clustered scheduling-node guards, configuration defaults, and monitoring behavior for all 20 Merchello hosted BackgroundService workers gated by HostedServiceRuntimeGate.
---

# Background Jobs

Merchello registers **20 hosted `BackgroundService` workers** in [`MerchelloBuilderExtensions.BackgroundJobs.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/DependencyInjection/MerchelloBuilderExtensions.BackgroundJobs.cs) (called from [`Startup.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Startup.cs)) that start automatically with the host. All database-accessing workers gate execution through `HostedServiceRuntimeGate`—waiting for Umbraco `RuntimeLevel.Run` (plus an initial migration delay), restricting clustered execution to scheduling nodes (`ServerRole.Single` or `ServerRole.SchedulingPublisher`), skipping cycles during seed-data installation where applicable, and retrying transient SQLite lock contention.

## Clustered / Load-Balanced Execution Guard

In load-balanced Umbraco deployments, `HostedServiceRuntimeGate.WaitForSchedulingNodeAsync()` and `ShouldExecuteTick()` inspect Umbraco's `IServerRoleAccessor`:

- **Scheduling nodes (`ServerRole.Single` and `ServerRole.SchedulingPublisher`):** Execute all scheduled database jobs normally.
- **Read-only replicas (`ServerRole.Subscriber` and `ServerRole.Unknown`):** Stand by without executing duplicate scheduled cycles, re-checking every 10 seconds so failover promotion to `SchedulingPublisher` activates jobs automatically without restarting the app.
- **`PresenceCleanupHostedService`** remains per-node because SignalR editing presence is managed locally per host instance.

## Job Inventory

| Job | Schedule / Interval | Config Section | Responsibility |
| --- | --- | --- | --- |
| `OutboundDeliveryJob` | `DeliveryIntervalSeconds` (`10s`, min `5s`) | `Merchello:Webhooks`, `Merchello:Email` | Processes pending/retrying webhooks & emails; purges expired delivery logs |
| `FulfilmentPollingJob` | `PollingIntervalMinutes` (`15m`) | `Merchello:Fulfilment` | Polls 3PL providers for order/shipment status updates |
| `FulfilmentRetryJob` | Fixed `1m` | `Merchello:Fulfilment` | Retries failed 3PL order submissions with configured backoff |
| `FulfilmentCleanupJob` | Fixed `24h` | `Merchello:Fulfilment` | Purges expired `FulfilmentSyncLog` and `FulfilmentWebhookLog` rows |
| `AbandonedCheckoutDetectionJob` | `CheckIntervalMinutes` (`15m`) | Backoffice (`Merchello > Settings > Checkout`) | Marks abandoned carts, triggers 3-stage recovery emails, expires old tokens |
| `ProductFeedRefreshJob` | `RefreshIntervalHours` (`3h`) | `Merchello:ProductFeeds` | Rebuilds enabled Google Shopping (XML + Promotions) and OpenAI (JSONL/JSON/CSV/TSV) product feeds |
| `ProductSyncWorkerJob` | `WorkerIntervalSeconds` (`10s`) | `Merchello:ProductSync` | Processes queued legacy CSV product import/export runs |
| `ProductSyncCleanupJob` | Fixed `24h` | `Merchello:ProductSync` | Purges expired product sync runs and CSV artifact files |
| `DataSyncWorkerJob` | Channel-signaled (fallback `10s`) | `Merchello:DataSync` | Processes queued DataSync multi-entity import/export runs (including AI-staged catalog sessions) |
| `DataSyncCleanupJob` | Fixed `24h` | `Merchello:DataSync` | Purges expired DataSync sessions, completed runs, and temporary CSV artifacts |
| `McpMaintenanceJob` | Fixed `1h` (`2m` startup delay) | `Merchello:Mcp` | Expires stale pending AI action proposals and purges expired OAuth authorize requests, codes, tokens, and aged MCP audit entries |
| `InvoiceReminderJob` | `CheckIntervalHours` (`24h`) | Backoffice (`Merchello > Settings > Store`) | Dispatches due-soon (`InvoiceReminderNotification`) and overdue (`InvoiceOverdueNotification`) alerts |
| `UnpaidInvoiceExpirationJob` | `UnpaidInvoiceExpirationIntervalMinutes` (`15m`) | `Merchello:Checkout` | Cancels unpaid, unconfirmed checkout ghost invoices older than `UnpaidInvoiceExpirationHours` (`24h`) and releases reserved stock |
| `BasketCleanupJob` | `BasketCleanupIntervalHours` (`6h`) | `Merchello:Checkout` | Purges inactive anonymous baskets (`CustomerId == null`) older than `AnonymousBasketRetentionDays` (`30d`) with no active abandoned checkout link or unpaid invoice |
| `ExchangeRateRefreshJob` | `RefreshIntervalMinutes` (`60m`) | `Merchello:ExchangeRates` | Refreshes currency rates from active provider; publishes refresh/failure notifications |
| `DiscountStatusJob` | Fixed `1m` | *(none)* | Transitions discounts `Scheduled -> Active` and `Active -> Expired` |
| `UpsellStatusJob` | Fixed `1m` status / `1h` cleanup | `Merchello:Upsells` | Transitions upsell rules `Scheduled -> Active -> Expired`; purges old `UpsellEvent` rows |
| `EmailAttachmentCleanupJob` | Fixed `6h` | `Merchello:Email` | Deletes orphaned email attachment temp folders past retention |
| `UcpSigningKeyRotationJob` | Fixed `24h` check | `Merchello:Protocols:Ucp` | Rotates UCP ES256 signing keys per policy and prunes expired UCP idempotency records (`ProtocolIdempotencyRecord`) and stale protocol sessions (`ProtocolSession`) |
| `PresenceCleanupHostedService` | Fixed `30s` (`45s` max age) | *(none)* | Sweeps stale in-memory SignalR backoffice editing-presence records and broadcasts updates |

## Configuration Defaults

Infrastructure worker settings live in `appsettings.json` (showing defaults; configuring any retry-delay array cleanly replaces the default array rather than appending to it):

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
    "Checkout": {
      "UnpaidInvoiceExpirationHours": 24,
      "UnpaidInvoiceExpirationIntervalMinutes": 15,
      "AnonymousBasketRetentionDays": 30,
      "BasketCleanupIntervalHours": 6
    },
    "ExchangeRates": {
      "RefreshIntervalMinutes": 60
    },
    "Upsells": {
      "EventRetentionDays": 90
    },
    "Protocols": {
      "Ucp": {
        "SigningKeyRotationDays": 90
      }
    }
  }
}
```

Merchant-facing job schedules are configured in Umbraco Backoffice (**Merchello > Settings**, persisted in `MerchelloStore`) rather than `appsettings.json`:

- **Abandoned Checkout (`Merchello > Settings > Checkout`):** `CheckIntervalMinutes` (`15`), `AbandonmentThresholdHours` (`1.0`), `FirstEmailDelayHours` (`1`), `ReminderEmailDelayHours` (`24`), `FinalEmailDelayHours` (`48`), `MaxRecoveryEmails` (`3`), `RecoveryExpiryDays` (`30`). Only `Merchello:AbandonedCheckout:RecoveryUrlBase` (`"/checkout/recover"`) lives in `appsettings.json`.
- **Invoice Reminders (`Merchello > Settings > Store`):** `CheckIntervalHours` (`24`), `ReminderDaysBeforeDue` (`7`), `OverdueReminderIntervalDays` (`7`), `MaxOverdueReminders` (`3`).

### Key Toggles & Notes

- **Disable unpaid checkout invoice auto-cancellation:** Set `Merchello:Checkout:UnpaidInvoiceExpirationHours` to `0`.
- **Disable anonymous basket cleanup:** Set `Merchello:Checkout:AnonymousBasketRetentionDays` to `0`.
- **Disable feed auto-refresh:** Set `Merchello:ProductFeeds:AutoRefreshEnabled` to `false`.
- **Disable UCP key rotation:** Set `Merchello:Protocols:Ucp:SigningKeyRotationDays` to `0` (or negative).
- **Pre-DB bootstrap:** `Merchello:AbandonedCheckout` (with legacy `Merchello:Checkout:AbandonedCart` fallback) and `Merchello:Invoices:Reminders` in `appsettings.json` only bootstrap initial defaults before Backoffice settings are saved; `StoreConfigurationHealthCheck` warns if merchant keys remain in `appsettings.json` afterward.

## Monitoring & Runtime Behavior

Jobs log via the standard .NET `ILogger` pipeline:

- **Startup & shutdown (`Information`):** Confirms job start, configured interval/retention, and graceful stop.
- **Activity (`Information` / `Debug`):** Per-cycle counts (polled orders, cleaned records, rotated keys).
- **Failures (`Error`):** Logged per cycle without terminating the hosted service; the job retries on its next timer tick. Set up alerts on recurring `Error` logs from `Merchello.*` job categories.

## Related Topics

- [Fulfilment System](../fulfilment/fulfilment-overview.md)
- [Email System](../email/email-overview.md)
- [Outbound Webhooks](../webhooks/webhooks-overview.md)
- [Product Feeds](../product-feeds/product-feeds-overview.md)
- [Umbraco EF Core Notes](../advanced/umbraco-ef-core.md)
- [Internal Events, Jobs & Caching Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/events-jobs-caching.md)
- [Internal EF Core & HostedServiceRuntimeGate Notes](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/ef-core-and-migrations.md)
