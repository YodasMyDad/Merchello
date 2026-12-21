---
description: Track inactive checkouts automatically, trigger staged recovery emails, and restore customer baskets via recovery links.
---

# Abandoned Cart Recovery

Merchello tracks checkouts once an email is captured, marks inactive carts abandoned, triggers up to three recovery emails, and restores baskets via signed recovery links. `IAbandonedCheckoutService`, `AbandonedCheckoutDetectionJob`, and `AbandonedCheckoutConversionHandler` register automatically via `AddMerchello()`.

Sources: [AbandonedCheckoutService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/AbandonedCheckoutService.cs) · [AbandonedCheckoutDetectionJob.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/AbandonedCheckoutDetectionJob.cs) · [AbandonedCheckoutSettings.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/AbandonedCheckoutSettings.cs)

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
| `Active` | `0` | Created on first email capture (`capture-email`, `capture-address`, or `SaveAddressesAsync`); `LastActivityUtc`, totals, and `LineItemsSnapshotJson` update on cart/shipping/discount changes. Never-abandoned `Active` rows (`DateAbandoned == null`) are deleted on order completion so normal checkouts never inflate metrics or fire `CheckoutRecoveryConvertedNotification`. |
| `Abandoned` | `10` | Inactive past `AbandonmentThresholdHours`; recovery token generated and `CheckoutAbandonedNotification` published. |
| `Recovered` | `20` | Customer opens a valid recovery link (idempotent) or returns directly to checkout; preserves original `DateAbandoned` and `RecoveryEmailsSent`. |
| `Converted` | `30` | `AbandonedCheckoutConversionHandler` (priority `1500`) on successful `PaymentCreatedNotification` (`PaymentSuccess && PaymentType.Payment`) or confirmed Purchase Order `InvoiceSavedNotification`; converts the genuinely abandoned primary record, deletes never-abandoned `Active` rows, and suppresses sibling open carts for the same buyer. Pre-payment invoice creation does not prematurely convert; unpaid invoice expiration resets `Active` timers cleanly. |
| `Expired` | `40` | Past `RecoveryExpiryDays` without conversion, manually dismissed (`POST .../expire`), or superseded by another completed order from the same customer/email. |

## Configuration

Thresholds and email delays are owned in **Merchello → Configuration & Developer → Store Settings → Checkout & Appearance** and resolved via `IMerchelloStoreSettingsService` (`appsettings.json` keys under `Merchello:AbandonedCheckout`—or legacy `Merchello:Checkout:AbandonedCart`—act only as pre-DB bootstrap defaults). Only `RecoveryUrlBase` lives in `appsettings.json` ([Configuration Reference](../getting-started/configuration-reference.md)):

| Setting | Owner | Default | Notes / Minimum |
|---------|-------|---------|-----------------|
| `Enabled` | Backoffice | `true` | Master toggle for tracking and scheduled recovery emails |
| `RequireMarketingConsent` | Backoffice | `false` | `false`: send unless unsubscribed; `true`: require `AcceptsMarketing == true` |
| `AbandonmentThresholdHours` | Backoffice | `1.0` | Min `0.5` hours |
| `RecoveryExpiryDays` | Backoffice | `30` | Min `1` day |
| `CheckIntervalMinutes` | Backoffice | `15` | Min `5` minutes |
| `FirstEmailDelayHours` | Backoffice | `1` | Hours after `DateAbandoned` |
| `ReminderEmailDelayHours` | Backoffice | `24` | Hours after email #1 |
| `FinalEmailDelayHours` | Backoffice | `48` | Hours after email #2 |
| `MaxRecoveryEmails` | Backoffice | `3` | Clamped `0–3` (`0` disables emails while keeping tracking active) |
| `RecoveryUrlBase` | `appsettings.json` (`Merchello:AbandonedCheckout`) | `/checkout/recover` | Relative to Store `WebsiteUrl`, or absolute URL for headless SPAs |

## Recovery Topics, Emails, Handlers & Consent

Six topics are registered in `Constants.EmailTopics` and `Constants.WebhookTopics` ([Email System](../email/email-overview.md), [Outbound Webhooks](../webhooks/webhooks-overview.md)):

| Topic | Notification | When Fired |
|-------|--------------|------------|
| `checkout.abandoned` | `CheckoutAbandonedNotification` | `Active → Abandoned` |
| `checkout.abandoned.first` | `CheckoutAbandonedFirstNotification` | Email #1 due |
| `checkout.abandoned.reminder` | `CheckoutAbandonedReminderNotification` | Email #2 due |
| `checkout.abandoned.final` | `CheckoutAbandonedFinalNotification` | Email #3 due |
| `checkout.recovered` | `CheckoutRecoveredNotification` | Customer opens recovery link (once) |
| `checkout.converted` | `CheckoutRecoveryConvertedNotification` | Tracked checkout completes payment |

Trigger outreach via **Backoffice Email Builder** (**Create Starter Emails** seeds ready-to-enable MJML templates delivered by `OutboundDeliveryJob`), **Webhooks**, or a custom handler (catch/log errors, never rethrow, and set `n.State["RecoveryHandled"] = true` when handling outreach externally so `RecoveryEmailsSent` advances):

```csharp
[NotificationHandlerPriority(1500)]
public class CustomRecoveryHandler(ILogger<CustomRecoveryHandler> logger)
    : INotificationAsyncHandler<CheckoutAbandonedFirstNotification>
{
    public Task HandleAsync(CheckoutAbandonedFirstNotification n, CancellationToken ct)
    {
        // Base (CheckoutAbandonedNotificationBase): AbandonedCheckoutId, BasketId, CustomerEmail,
        // CustomerName, BasketTotal, CurrencyCode, CurrencySymbol, FormattedTotal, RecoveryLink,
        // UnsubscribeLink, LineItems (List<AbandonedCheckoutLineItemSnapshot>), EmailSequenceNumber (1-3), ItemCount
        n.State["RecoveryHandled"] = true;
        return Task.CompletedTask;
    }
}
```

- **Unsubscribe & RFC 8058:** Every recovery notification includes a Data Protection-signed `UnsubscribeLink` (`/checkout/recovery/unsubscribe?token=...`). `CheckoutRecoveryUnsubscribeController` supports browser confirmation (`GET`/`POST /checkout/recovery/unsubscribe`) and RFC 8058 one-click (`POST` with `List-Unsubscribe=One-Click`, paired with `List-Unsubscribe` / `List-Unsubscribe-Post` headers). `POST` requests are rate-limited to **20 requests/min per IP** (`cart-unsubscribe:{ip}`), and both `GET` and `POST` emit `Cache-Control: no-store` and `Referrer-Policy: no-referrer`. Unsubscribing sets `IsUnsubscribed = true` and `DateUnsubscribedUtc` across open records for that email **and** propagates `AcceptsMarketing = false`, `AcceptsMarketingUpdatedAtUtc`, `MarketingConsentSource = "abandoned_checkout_unsubscribe"`, and `MarketingOptInLevel = Unknown` to matching non-anonymized `Customer` records (publishing `CustomerSavedNotification`; explicit future checkout opt-in clears it).

## Basket Restoration

Opening `/checkout/recover/{token}` (`MerchelloCheckoutController`) or `GET /api/merchello/checkout/recover/{token}` (rate-limited **10/min/IP**):

1. Validates token is unexpired and not `Converted`/`Expired` (MVC renders `RecoveryStatus.cshtml` for expired/completed/invalid links).
2. Restores saved billing/shipping addresses and currency from the snapshot (unauthenticated devices opening a customer-owned link see street/email/phone PII masked to country/region until sign-in).
3. Refreshes prices, promotions, and availability (`RefreshRecoveredBasketAsync`), showing price-change or out-of-stock notices via a dismissible recovery banner.
4. Marks status `Recovered` (idempotent) and publishes `CheckoutRecoveredNotification`.
5. Sets guest `MerchBasketId` cookie (honouring `Merchello:Cookies` `SameSite`/`Domain`/`Path`, preserving prior DB guest baskets) and redirects to `/checkout/information` (MVC) or returns basket + `hasUnavailableItems` / `unavailableItems` (API).

!!! tip "Headless & SPA recovery routes"
    When `Merchello:EnableCheckout` is `false`, point `Merchello:AbandonedCheckout:RecoveryUrlBase` to your SPA route (e.g. `"/recover-cart"` or an absolute HTTPS URL). Call `GET /api/merchello/checkout/recover/{token}` with `credentials: "include"` (optionally previewing via `GET /api/merchello/checkout/recover/{token}/validate`) before routing to checkout ([Headless & SPA Guide](../getting-started/headless-spa-guide.md)).

## Admin API (`/umbraco/api/v1`) & Background Job

[`AbandonedCheckoutApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/AbandonedCheckoutApiController.cs) requires `MerchelloAuthorizationPolicies.SectionAccessMerchello` plus per-endpoint granular policies (`OrdersRead`, `OrdersReadOrReportsRead`, or `OrdersWrite`):

| Method | Endpoint | Policy | Purpose |
|--------|----------|--------|---------|
| `GET` | `/umbraco/api/v1/abandoned-checkouts` | `OrdersRead` | Paginated list (`page`, `pageSize`, `status`, `search`, `fromDate`, `toDate`, `orderBy`: `DateAbandoned`/`LastActivity`/`Total`/`Email`, `descending`) |
| `GET` | `/umbraco/api/v1/abandoned-checkouts/{id}` | `OrdersRead` | Detail with address snapshots, live basket or `LineItemsSnapshotJson`, consent/unsubscribed state, non-rotating `RecoveryLink` |
| `GET` | `/umbraco/api/v1/abandoned-checkouts/stats` | `OrdersReadOrReportsRead` | `AbandonedCheckoutStatsDto` (`fromDate`, `toDate`): denominator includes `Abandoned`, `Recovered`, genuinely abandoned `Converted`, `Expired`; includes `hasEnabledRecoveryEmails`, `recoveryEmailsEnabled`, `maxRecoveryEmails` |
| `GET` | `/umbraco/api/v1/abandoned-checkouts/{id}/recovery-link` | `OrdersRead` | Existing valid recovery link **without** token rotation (Copy Link) |
| `GET` | `/umbraco/api/v1/abandoned-checkouts/{id}/deliveries` | `OrdersRead` | Email delivery history (`List<EmailDeliveryDto>`) |
| `POST` | `/umbraco/api/v1/abandoned-checkouts/{id}/resend-email` | `OrdersWrite` | Manually trigger next recovery email (`ResendRecoveryEmailAsync`; validates config, cap, unsubscribe) |
| `POST` | `/umbraco/api/v1/abandoned-checkouts/{id}/regenerate-link` | `OrdersWrite` | Rotates token & extends expiry (blocked for `Converted`/`Expired` or missing basket) |
| `POST` | `/umbraco/api/v1/abandoned-checkouts/{id}/expire` | `OrdersWrite` | Manually dismisses checkout and revokes recovery token |

`AbandonedCheckoutDetectionJob` (`BackgroundService`, `HostedServiceRuntimeGate` + SQLite lock retry; [Background Jobs](../background-jobs/background-jobs.md)) delays 30s after startup and runs every `CheckIntervalMinutes` (min 5 min) when `Enabled` is `true`: (1) `DetectAbandonedCheckoutsAsync`, (2) `SendScheduledRecoveryEmailsAsync` (checks consent, unsubscribe, recent paid orders, and configured email/webhook/handler outreach before incrementing counts), (3) `ExpireOldRecoveriesAsync` (`RecoveryTokenExpiresUtc` / `RecoveryExpiryDays`).
