---
description: Track inactive checkouts automatically, trigger staged recovery emails, and restore customer baskets via recovery links.
---

# Abandoned Cart Recovery

Merchello tracks checkouts once a customer's email is captured, marks inactive carts as abandoned, triggers up to three recovery emails, and restores baskets via recovery links. `IAbandonedCheckoutService`, `AbandonedCheckoutDetectionJob`, and `AbandonedCheckoutConversionHandler` are registered automatically by `AddMerchello()`. Configure recovery email templates (or webhooks/handlers) in the backoffice to begin outreach.

Source: [AbandonedCheckoutService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/AbandonedCheckoutService.cs) · [AbandonedCheckoutDetectionJob.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/AbandonedCheckoutDetectionJob.cs) · [AbandonedCheckoutSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/AbandonedCheckoutSettings.cs)

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/orders/abandoned-checkouts</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Abandoned Checkouts Workspace](../assets/screenshots/backoffice-abandoned-checkouts.png){ loading=lazy }

<figcaption><strong>Abandoned Checkouts Dashboard:</strong> Monitor active, abandoned, recovered, and converted carts, track recovery email counts, and copy direct recovery links.</figcaption>
</figure>

## Lifecycle & Automatic Tracking

| `AbandonedCheckoutStatus` | Value | Trigger |
|---------------------------|-------|---------|
| `Active` | `0` | Created on first email capture (`capture-email`, `capture-address`, or `SaveAddressesAsync`); `LastActivityUtc` updates on shipping, discount, and quantity changes |
| `Abandoned` | `10` | Inactive past `AbandonmentThresholdHours`; recovery token generated |
| `Recovered` | `20` | Customer opens a valid recovery link (idempotent) |
| `Converted` | `30` | `AbandonedCheckoutConversionHandler` (priority `1500`) on successful `PaymentCreatedNotification` (`PaymentSuccess && PaymentType.Payment`); stops remaining emails; pre-payment invoice creation does not prematurely convert |
| `Expired` | `40` | Past `RecoveryExpiryDays` without conversion |

## Configuration

Schedule thresholds and recovery email delays are managed in **Umbraco Backoffice (`Merchello > Settings > Checkout`)** and resolved at runtime via `IMerchelloStoreSettingsService` (`appsettings.json` keys under `Merchello:AbandonedCheckout`, or legacy `Merchello:Checkout:AbandonedCart` where canonical `Merchello:AbandonedCheckout` takes precedence, serve only as initial pre-DB bootstrap defaults and trigger a health check warning if left behind after saving Backoffice settings). Only `RecoveryUrlBase` is an `appsettings.json` infrastructure setting:

| Setting | Owner | Default | Notes / Minimum |
|---------|-------|---------|-----------------|
| `AbandonmentThresholdHours` | Backoffice (`Merchello > Settings > Checkout`) | `1.0` | Min `0.5` hours (enforced by job) |
| `RecoveryExpiryDays` | Backoffice (`Merchello > Settings > Checkout`) | `30` | Min `1` day |
| `CheckIntervalMinutes` | Backoffice (`Merchello > Settings > Checkout`) | `15` | Min `5` minutes |
| `FirstEmailDelayHours` | Backoffice (`Merchello > Settings > Checkout`) | `1` | Hours after `DateAbandoned` |
| `ReminderEmailDelayHours` | Backoffice (`Merchello > Settings > Checkout`) | `24` | Hours after email #1 |
| `FinalEmailDelayHours` | Backoffice (`Merchello > Settings > Checkout`) | `48` | Hours after email #2 |
| `MaxRecoveryEmails` | Backoffice (`Merchello > Settings > Checkout`) | `3` | Max sequence emails per checkout |
| `RecoveryUrlBase` | `appsettings.json` (`Merchello:AbandonedCheckout`) | `/checkout/recover` | Relative route appended to Store `WebsiteUrl` |

```json
{
  "Merchello": {
    "AbandonedCheckout": {
      "RecoveryUrlBase": "/checkout/recover"
    }
  }
}
```

## Recovery Topics, Emails & Handlers

Six topics are registered in both `Constants.EmailTopics` and `Constants.WebhookTopics` ([Email System](../email/email-overview.md), [Outbound Webhooks](../webhooks/webhooks-overview.md)):

| Topic | Notification | When Fired |
|-------|--------------|------------|
| `checkout.abandoned` | `CheckoutAbandonedNotification` | Status transitions `Active → Abandoned` |
| `checkout.abandoned.first` | `CheckoutAbandonedFirstNotification` | Email #1 due |
| `checkout.abandoned.reminder` | `CheckoutAbandonedReminderNotification` | Email #2 due |
| `checkout.abandoned.final` | `CheckoutAbandonedFinalNotification` | Email #3 due |
| `checkout.recovered` | `CheckoutRecoveredNotification` | Customer opens recovery link (once) |
| `checkout.converted` | `CheckoutRecoveryConvertedNotification` | Tracked checkout completes payment |

Trigger outreach via **Backoffice Email Builder** (enable templates for `first`/`reminder`/`final`, delivered via `OutboundDeliveryJob`), **Webhooks** (Klaviyo, Mailchimp, etc.), or a **custom handler** (catch/log errors, never rethrow):

```csharp
[NotificationHandlerPriority(1500)]
public class CustomRecoveryHandler(ILogger<CustomRecoveryHandler> logger)
    : INotificationAsyncHandler<CheckoutAbandonedFirstNotification>
{
    public Task HandleAsync(CheckoutAbandonedFirstNotification n, CancellationToken ct)
    {
        // Base properties (CheckoutAbandonedNotificationBase):
        // AbandonedCheckoutId, BasketId, CustomerEmail, CustomerName, BasketTotal,
        // CurrencyCode, CurrencySymbol, FormattedTotal, RecoveryLink, EmailSequenceNumber (1-3), ItemCount
        return Task.CompletedTask;
    }
}
```

## Basket Restoration

Opening `/checkout/recover/{token}` (`MerchelloCheckoutController`) or `GET /api/merchello/checkout/recover/{token}` (rate-limited **10/min/IP**):

1. Validates token exists, is unexpired, and status is not `Converted` or `Expired`.
2. Restores saved billing/shipping addresses and currency from the abandoned snapshot onto the basket.
3. Marks status `Recovered` (idempotent) and publishes `CheckoutRecoveredNotification`.
4. Sets the guest `MerchBasketId` cookie (honoring `Merchello:Cookies` `SameSite`/`Domain`/`Path`, without deleting previous guest baskets in DB) and either redirects to `/checkout/information` (MVC) or returns the basket plus `hasUnavailableItems` / `unavailableItems` stock & shipping checks (API).

!!! tip "Headless & SPA recovery routes"
    When `Merchello:EnableCheckout` is `false`, set `Merchello:AbandonedCheckout:RecoveryUrlBase` in `appsettings.json` to your SPA route (e.g., `"/recover-cart"`). Have that page call `GET /api/merchello/checkout/recover/{token}` with `credentials: "include"` (optionally previewing via `GET /api/merchello/checkout/recover/{token}/validate`) before navigating to your SPA checkout. See the [Headless & SPA Guide](../getting-started/headless-spa-guide.md).

## Admin API (`/umbraco/api/v1`)

[`AbandonedCheckoutApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/AbandonedCheckoutApiController.cs):

| Method | Endpoint | Purpose |
|--------|----------|---------|
| `GET` | `/umbraco/api/v1/abandoned-checkouts` | Paginated list (`page`, `pageSize`, `status`, `search`, `fromDate`, `toDate`, `orderBy`: `DateAbandoned`/`LastActivity`/`Total`/`Email`, `descending`) |
| `GET` | `/umbraco/api/v1/abandoned-checkouts/{id}` | Detail with address snapshots, line items, and active recovery link |
| `GET` | `/umbraco/api/v1/abandoned-checkouts/stats` | `AbandonedCheckoutStatsDto` (`fromDate`, `toDate`): `totalAbandoned`, `totalRecovered`, `totalConverted`, `recoveryRate`, `conversionRate`, `totalValueAbandoned`, `totalValueRecovered`, `formattedValueAbandoned`, `formattedValueRecovered`, `currencyCode`, `currencySymbol` |
| `POST` | `/umbraco/api/v1/abandoned-checkouts/{id}/resend-email` | Manually publishes next sequence email (`Abandoned` status + email required) |
| `POST` | `/umbraco/api/v1/abandoned-checkouts/{id}/regenerate-link` | Generates fresh recovery link (`RegenerateRecoveryLinkResultDto`) |

## Background Job

`AbandonedCheckoutDetectionJob` (`BackgroundService`, `HostedServiceRuntimeGate` + SQLite lock retry; [Background Jobs](../background-jobs/background-jobs.md)) waits 30 seconds after startup and runs every `CheckIntervalMinutes` (min 5 min):

1. `DetectAbandonedCheckoutsAsync`: marks inactive `Active` records `Abandoned`, generates tokens, publishes `CheckoutAbandonedNotification`.
2. `SendScheduledRecoveryEmailsAsync`: publishes due sequence notifications up to `MaxRecoveryEmails`.
3. `ExpireOldRecoveriesAsync`: marks expired records `Expired`.
