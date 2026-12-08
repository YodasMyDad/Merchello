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
| `Active` | `0` | Created on first email capture (`capture-email`, `capture-address`, or `SaveAddressesAsync`); `LastActivityUtc`, totals, and `LineItemsSnapshotJson` update on shipping, discount, and quantity changes. **Never-abandoned `Active` records (`DateAbandoned == null`) are deleted on order completion** so normal checkouts never inflate abandonment metrics or fire `CheckoutRecoveryConvertedNotification`. |
| `Abandoned` | `10` | Inactive past `AbandonmentThresholdHours`; recovery token generated and `CheckoutAbandonedNotification` published. |
| `Recovered` | `20` | Customer opens a valid recovery link (idempotent) or returns directly to checkout; preserves original `DateAbandoned` and `RecoveryEmailsSent`. |
| `Converted` | `30` | `AbandonedCheckoutConversionHandler` (priority `1500`) on successful `PaymentCreatedNotification` (`PaymentSuccess && PaymentType.Payment`) or confirmed Purchase Order `InvoiceSavedNotification`; converts the genuinely abandoned primary record, deletes never-abandoned `Active` rows, and suppresses sibling open carts for the same buyer. Pre-payment invoice creation does not prematurely convert; unpaid invoice expiration resets `Active` timers cleanly without leaving orphan abandonment. |
| `Expired` | `40` | Past `RecoveryExpiryDays` without conversion, manually dismissed in Backoffice (`POST .../expire`), or superseded by another completed order from the same customer/email. |

## Configuration

Schedule thresholds and recovery email delays are managed in **Umbraco Backoffice (`Merchello > Settings > Checkout`)** and resolved at runtime via `IMerchelloStoreSettingsService` (`appsettings.json` keys under `Merchello:AbandonedCheckout`, or legacy `Merchello:Checkout:AbandonedCart` where canonical `Merchello:AbandonedCheckout` takes precedence, serve only as initial pre-DB bootstrap defaults and trigger a health check warning if left behind after saving Backoffice settings). Only `RecoveryUrlBase` is an `appsettings.json` infrastructure setting:

| Setting | Owner | Default | Notes / Minimum |
|---------|-------|---------|-----------------|
| `Enabled` | Backoffice (`Merchello > Settings > Checkout`) | `true` | Master toggle for abandoned checkout tracking and scheduled recovery emails |
| `RequireMarketingConsent` | Backoffice (`Merchello > Settings > Checkout`) | `false` | When `false` (default), sends recovery emails unless the customer unsubscribed; when `true`, sends only when `AcceptsMarketing == true` |
| `AbandonmentThresholdHours` | Backoffice (`Merchello > Settings > Checkout`) | `1.0` | Min `0.5` hours (enforced by job) |
| `RecoveryExpiryDays` | Backoffice (`Merchello > Settings > Checkout`) | `30` | Min `1` day |
| `CheckIntervalMinutes` | Backoffice (`Merchello > Settings > Checkout`) | `15` | Min `5` minutes |
| `FirstEmailDelayHours` | Backoffice (`Merchello > Settings > Checkout`) | `1` | Hours after `DateAbandoned` |
| `ReminderEmailDelayHours` | Backoffice (`Merchello > Settings > Checkout`) | `24` | Hours after email #1 |
| `FinalEmailDelayHours` | Backoffice (`Merchello > Settings > Checkout`) | `48` | Hours after email #2 |
| `MaxRecoveryEmails` | Backoffice (`Merchello > Settings > Checkout`) | `3` | Clamped to `0–3` (`0` disables scheduled recovery emails while keeping tracking active) |
| `RecoveryUrlBase` | `appsettings.json` (`Merchello:AbandonedCheckout`) | `/checkout/recover` | Relative route appended to Store `WebsiteUrl`, or absolute URL for headless SPAs |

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

Trigger outreach via **Backoffice Email Builder** (use **Create Starter Emails** to seed ready-to-enable MJML templates for `first`/`reminder`/`final`, delivered via `OutboundDeliveryJob`), **Webhooks** (Klaviyo, Mailchimp, etc.), or a **custom handler** (catch/log errors, never rethrow, and set `notification.State["RecoveryHandled"] = true` when handling recovery outside Merchello's built-in email/webhook pipeline so `RecoveryEmailsSent` advances accurately):

```csharp
[NotificationHandlerPriority(1500)]
public class CustomRecoveryHandler(ILogger<CustomRecoveryHandler> logger)
    : INotificationAsyncHandler<CheckoutAbandonedFirstNotification>
{
    public Task HandleAsync(CheckoutAbandonedFirstNotification n, CancellationToken ct)
    {
        // Base properties (CheckoutAbandonedNotificationBase):
        // AbandonedCheckoutId, BasketId, CustomerEmail, CustomerName, BasketTotal,
        // CurrencyCode, CurrencySymbol, FormattedTotal, RecoveryLink, UnsubscribeLink,
        // LineItems (List<AbandonedCheckoutLineItemSnapshot>), EmailSequenceNumber (1-3), ItemCount
        n.State["RecoveryHandled"] = true;
        return Task.CompletedTask;
    }
}
```

### Consent & One-Click Unsubscribe

- By default (`RequireMarketingConsent = false`), recovery emails send to any abandoned checkout with an email address unless the shopper has unsubscribed. Enabling **Require Marketing Consent** restricts automated recovery emails to checkouts where `AcceptsMarketing == true`.
- Every recovery notification includes a Data Protection-signed `UnsubscribeLink` (`/checkout/recovery/unsubscribe?token=...`).
- `CheckoutRecoveryUnsubscribeController` supports both browser confirmation (`GET`/`POST /checkout/recovery/unsubscribe`) and **RFC 8058** one-click mail client unsubscribe (`POST` with `List-Unsubscribe=One-Click`, paired with `List-Unsubscribe` and `List-Unsubscribe-Post` headers injected automatically on abandoned-cart emails).
- Unsubscribing marks `IsUnsubscribed = true` and `DateUnsubscribedUtc` across open records for that email, immediately halting scheduled and manual recovery emails (a customer who later explicitly opts back in via checkout clears `IsUnsubscribed`).

## Basket Restoration

Opening `/checkout/recover/{token}` (`MerchelloCheckoutController`) or `GET /api/merchello/checkout/recover/{token}` (rate-limited **10/min/IP**):

1. Validates token exists, is unexpired, and status is not `Converted` or `Expired` (browser route renders a dedicated friendly `RecoveryStatus.cshtml` page with clear messaging for expired, already-completed, or invalid links).
2. Restores saved billing/shipping addresses and currency from the abandoned snapshot onto the basket (when an unauthenticated device opens a customer-owned basket link, street/email/phone PII is masked to country/region only until sign-in).
3. Refreshes catalog prices, promotions, and availability (`RefreshRecoveredBasketAsync`), surfacing any price-change or out-of-stock notices via a dismissible recovery banner in checkout.
4. Marks status `Recovered` (idempotent) and publishes `CheckoutRecoveredNotification`.
5. Sets the guest `MerchBasketId` cookie (honoring `Merchello:Cookies` `SameSite`/`Domain`/`Path`, without deleting previous guest baskets in DB) and either redirects to `/checkout/information` (MVC) or returns the basket plus `hasUnavailableItems` / `unavailableItems` stock & shipping checks (API).

!!! tip "Headless & SPA recovery routes"
    When `Merchello:EnableCheckout` is `false`, set `Merchello:AbandonedCheckout:RecoveryUrlBase` in `appsettings.json` to your SPA route (e.g., `"/recover-cart"` or an absolute HTTPS URL). Have that page call `GET /api/merchello/checkout/recover/{token}` with `credentials: "include"` (optionally previewing via `GET /api/merchello/checkout/recover/{token}/validate`) before navigating to your SPA checkout. See the [Headless & SPA Guide](../getting-started/headless-spa-guide.md).

## Admin API (`/umbraco/api/v1`)

[`AbandonedCheckoutApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/AbandonedCheckoutApiController.cs):

| Method | Endpoint | Purpose |
|--------|----------|---------|
| `GET` | `/umbraco/api/v1/abandoned-checkouts` | Paginated list (`page`, `pageSize`, `status`, `search`, `fromDate`, `toDate`, `orderBy`: `DateAbandoned`/`LastActivity`/`Total`/`Email`, `descending`) |
| `GET` | `/umbraco/api/v1/abandoned-checkouts/{id}` | Detail with address snapshots, live basket or persisted `LineItemsSnapshotJson` items, consent/unsubscribed state, and non-rotating `RecoveryLink` |
| `GET` | `/umbraco/api/v1/abandoned-checkouts/stats` | `AbandonedCheckoutStatsDto` (`fromDate`, `toDate`): includes `Abandoned`, `Recovered`, genuinely abandoned `Converted`, and `Expired` in the denominator, plus `hasEnabledRecoveryEmails`, `recoveryEmailsEnabled`, and `maxRecoveryEmails` |
| `GET` | `/umbraco/api/v1/abandoned-checkouts/{id}/recovery-link` | Fetches the existing valid recovery link **without** rotating the token (used by Copy Link) |
| `GET` | `/umbraco/api/v1/abandoned-checkouts/{id}/deliveries` | Returns email delivery history (`List<EmailDeliveryDto>`) for this abandoned checkout |
| `POST` | `/umbraco/api/v1/abandoned-checkouts/{id}/resend-email` | Manually triggers the next recovery email via `ResendRecoveryEmailAsync` (validates enabled config, cap, and unsubscribe state) |
| `POST` | `/umbraco/api/v1/abandoned-checkouts/{id}/regenerate-link` | Rotates the recovery token and extends expiry (blocked for `Converted`/`Expired` or missing baskets) |
| `POST` | `/umbraco/api/v1/abandoned-checkouts/{id}/expire` | Manually expires/dismisses the checkout and revokes its recovery token |

## Background Job

`AbandonedCheckoutDetectionJob` (`BackgroundService`, `HostedServiceRuntimeGate` + SQLite lock retry; [Background Jobs](../background-jobs/background-jobs.md)) waits 30 seconds after startup and runs every `CheckIntervalMinutes` (min 5 min) when `Enabled` is `true`:

1. `DetectAbandonedCheckoutsAsync`: marks inactive `Active` records `Abandoned`, generates tokens, publishes `CheckoutAbandonedNotification`.
2. `SendScheduledRecoveryEmailsAsync`: checks consent, unsubscribe status, recent paid orders for the same customer/email (suppressing redundant outreach), and enabled email/webhook/custom handlers before publishing due sequence notifications up to `MaxRecoveryEmails` (prevents phantom counter increments when no outreach is configured).
3. `ExpireOldRecoveriesAsync`: marks records past `RecoveryTokenExpiresUtc` or `RecoveryExpiryDays` as `Expired`.
