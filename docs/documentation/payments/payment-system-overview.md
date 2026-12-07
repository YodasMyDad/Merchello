---
description: Understand Merchello's three-layer payment architecture, checkout integration modes, webhook deduplication, payment status calculation, and multi-currency rules.
---

# Payment System Overview

Accepting payments in Merchello is organized into three layers so you can swap gateways, add wallets, or support offline B2B invoicing without rewriting checkout logic:

1. **Payment Provider** (e.g., Stripe, PayPal, Mollie): a gateway plugin (`IPaymentProvider`) that talks to the external API, renders or redirects to the provider's UI, and verifies incoming webhooks.
2. **Payment Methods** (e.g., Credit/Debit Cards, Apple Pay, PayPal, Purchase Order): the individual checkout options a provider exposes. You toggle, label, and reorder these per provider in the backoffice.
3. **Payment Lifecycle** (`Session → Webhook / Return → Recorded Payment`): managed centrally by [`IPaymentService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Interfaces/IPaymentService.cs), which handles invoice creation, exchange-rate locking, idempotent payment recording, refunds, and balance status.

!!! warning "Single source of truth for payment status"
    Never recompute payment status, refund totals, or balance due in controllers, views, or JavaScript. Always call `IPaymentService.CalculatePaymentStatus()` (synchronous, on already-loaded payments) or `GetInvoicePaymentStatusAsync()` (async, loads payments from the database).

## Choosing an Integration Experience (`IntegrationType`)

Each payment method declares an `IntegrationType` that controls how customers pay, how polished checkout feels, and what your PCI compliance scope looks like:

| Integration Type | Customer Experience | PCI Scope & Store-Owner Trade-Off | Examples |
|------------------|---------------------|-----------------------------------|----------|
| `HostedFields` | Card fields render seamlessly inside your checkout page via provider-hosted iframes. | **Low (SAQ A / A-EP):** card details go straight to the gateway, never your server. Best on-page checkout polish and conversion. | Stripe Payment Element (`cards-elements`), Braintree Hosted Fields, WorldPay Access Checkout |
| `Widget` | Provider renders its own branded button or modal sheet (often usable as one-click Express Checkout). | **Lowest (SAQ A):** provider handles authentication, biometrics, and address autofill. Great for mobile conversion. | Apple Pay, Google Pay, PayPal Buttons, Shop Pay, Klarna |
| `Redirect` | Customer is redirected to the provider's hosted payment page, then sent back to `/checkout/return`. | **Lowest (SAQ A):** minimal frontend effort and automatic support for local bank methods (iDEAL, MobilePay, etc.), at the cost of leaving your domain briefly. | Stripe Checkout (`cards`), Mollie, Quickpay, Revolut, Amazon Pay |
| `DirectForm` | Checkout collects simple store-defined fields (such as a Purchase Order number) without calling an external gateway. | **None (no card data):** invoice creation is **deferred until form submission**, avoiding abandoned unpaid invoices if the customer switches methods. | Manual Purchase Order (`purchaseorder`) |

## End-to-End Payment Flow

Storefront payment endpoints live under `/api/merchello/checkout/*` (see [Checkout API](../checkout/checkout-api.md), implemented in [`CheckoutPaymentsApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutPaymentsApiController.cs)):

```mermaid
flowchart TB
    Start["Shopper clicks Pay"] --> Init["POST /api/merchello/checkout/pay<br/>Creates or reuses unpaid Invoice (deferred for DirectForm)<br/>Locks PricingExchangeRate + calls provider.CreatePaymentSessionAsync()"]
    Init --> UI["Browser completes provider UI<br/>(HostedFields · Widget · Redirect · DirectForm)"]
    UI --> Sync["Client Confirmation<br/>POST /process-payment · /process-direct-payment · GET /return"]
    UI --> Hook["Async Gateway Webhook<br/>POST /umbraco/merchello/webhooks/payments/{alias}"]
    Sync --> Record["IPaymentService.RecordPaymentAsync()<br/>Deduped by IdempotencyKey · WebhookEventId · TransactionId"]
    Hook --> Record
    Record --> Notify["Publish PaymentCreatedNotification<br/>+ Deferred Invoice/Order emails, webhooks & downloads"]
    Notify --> Confirm["Redirect → /checkout/confirmation/{invoiceId}"]
```

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/providers/payments</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Payment Providers Hub](../assets/screenshots/backoffice-providers-payments.png){ loading=lazy }

<figcaption><strong>Payment Providers Hub:</strong> Drag to reorder checkout payment methods, preview what shoppers see, test connections, and simulate webhooks across all 10 built-in providers.</figcaption>
</figure>

!!! tip "Why Webhooks Are Essential"
    Do not rely on the customer's browser returning to `/checkout/return` alone. Customers close tabs early, lose mobile connectivity after 3D Secure, or pay via asynchronous bank methods that settle minutes later.

    Configuring each provider's webhook endpoint (`/umbraco/merchello/webhooks/payments/{providerAlias}`) guarantees that Merchello still records the payment, fires order confirmation emails, and submits orders to fulfilment even if the browser disappears. If both the return URL and the webhook arrive for the same payment, Merchello deduplicates them safely so the invoice is never double-credited.

!!! note "Digital-only invoices"
    When a digital-only invoice is fully paid, `DigitalProductPaymentHandler` (priority `1500` on `PaymentCreatedNotification`) automatically generates secure download links and completes the order without requiring shipment. See [Digital Products](../products/digital-products.md).

## Payment Status

[`IPaymentService.CalculatePaymentStatus`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Interfaces/IPaymentService.cs#L114) is intentionally synchronous (in-memory calculation over loaded payments) and returns [`PaymentStatusDetails`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Models/PaymentStatusDetails.cs):

| Property | Description |
|----------|-------------|
| `Status` | [`InvoicePaymentStatus`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Models/InvoicePaymentStatus.cs): `Unpaid`, `AwaitingPayment`, `PartiallyPaid`, `Paid`, `PartiallyRefunded`, `Refunded` |
| `StatusDisplay` | Human-readable label (e.g., `"Partially Refunded"`) |
| `TotalPaid` / `TotalPaidInStoreCurrency` | Sum of successful captured `PaymentType.Payment` rows |
| `TotalAuthorized` / `TotalAuthorizedInStoreCurrency` | Sum of successful authorized (uncaptured) `PaymentType.Payment` rows awaiting capture or void |
| `HasActiveDispute` | `true` when any payment on the invoice has an open chargeback/dispute |
| `TotalRefunded` / `TotalRefundedInStoreCurrency` | Sum of `Math.Abs(Amount)` across successful refund rows (positive) |
| `NetPayment` / `NetPaymentInStoreCurrency` | `TotalPaid - TotalRefunded` |
| `BalanceDue` / `BalanceDueInStoreCurrency` | Remaining amount due (clamped to `0`) |
| `CreditDue` / `CreditDueInStoreCurrency` | Overpayment beyond invoice total (`>= 0`) |
| `MaxRiskScore`, `MaxRiskScoreSource`, `RiskLevel` | Highest fraud score (0–100) and level (`high` >=75, `medium` >=50, `low` >=25, `minimal` <25) |

```csharp
// Already have payments loaded (sync):
var details = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
{
    Payments = payments,
    InvoiceTotal = invoice.Total,
    CurrencyCode = invoice.CurrencyCode,
    InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
    StoreCurrencyCode = invoice.StoreCurrencyCode
});

// Let the service load payments (async):
var status = await paymentService.GetInvoicePaymentStatusAsync(invoiceId, ct);
```

## Idempotency and Deduplication

`Payment.IdempotencyKey` and `Payment.WebhookEventId` (on [`Payment`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Models/Payment.cs)) prevent double-charges and duplicate payment rows across retries and concurrent webhook deliveries. Every custom payment flow must preserve them:

- **Idempotency keys:** Accepted on `ProcessPaymentRequest`, `RecordPaymentParameters`, `ProcessRefundParameters`, `ProcessSavedPaymentMethodDto`, and `ChargeSavedMethodParameters`. `IPaymentIdempotencyService` checks `Payment.IdempotencyKey` in the database and holds a 5-minute in-flight marker to block concurrent retries. `RecordPaymentAsync` also checks `IdempotencyKey`, `WebhookEventId`, and `TransactionId` (with a database unique-constraint fallback for concurrent inserts).
- **Webhook event IDs:** `PaymentWebhookController` populates `Payment.WebhookEventId` from `WebhookProcessingResult` and deduplicates via `IWebhookSecurityService` (database check + 5-minute in-flight marker) and `GetPaymentByTransactionIdAsync`. Custom providers must return a stable `TransactionId` (or `AlreadyProcessed = true`) from `ProcessWebhookAsync`.

## Incoming Webhooks

All payment providers POST webhook notifications to [`PaymentWebhookController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/PaymentWebhookController.cs):

```text
POST /umbraco/merchello/webhooks/payments/{providerAlias}
```

Processing pipeline:

1. **Rate limiting:** Enforces 60 requests/minute per provider and IP via `IWebhookSecurityService` (returns `429` when exceeded).
2. **Provider lookup:** Resolves the provider with `requireEnabled: false`, so disabled providers still process delayed webhooks for in-flight orders. Supports both raw JSON bodies and Braintree's `application/x-www-form-urlencoded` (`bt_signature` / `bt_payload`).
3. **Signature verification:** Calls `provider.ValidateWebhookAsync()`, which fails closed (`false` by default) if the signature is missing, invalid, or the webhook secret is not configured.
4. **Parsing & deduplication:** Calls `provider.ProcessWebhookAsync()` and deduplicates via `WebhookEventId` and `TransactionId`.
5. **Recording, reconciliation & notifications:**
   - `PaymentCompleted`: persists the payment via `RecordPaymentAsync()` (honoring `PaymentCaptureStatus.Authorized` vs `Captured`, transitioning authorized payments to captured, and backfilling async settlement/risk data) and publishes deferred invoice/order notifications.
   - `PaymentFailed` / `PaymentCancelled`: reconciles failures and authorization cancellations via `RecordPaymentFailureAsync()` and publishes `PaymentFailedNotification`.
   - `RefundCompleted`: reconciles gateway-initiated refunds via `RecordWebhookRefundAsync()` (supporting both per-refund and cumulative provider amounts) so Merchello balances stay aligned even when a refund is issued in the gateway dashboard.
   - `DisputeOpened` / `DisputeResolved`: reconciles chargebacks via `RecordPaymentDisputeAsync()` and publishes `PaymentDisputeOpenedNotification` / `PaymentDisputeResolvedNotification`. On dispute open, `PaymentDisputeOrderHoldHandler` (priority `1600`) automatically places unshipped orders (`Pending`, `ReadyToFulfill`, `Processing`) into `OnHold` to prevent dispatch while the dispute is under review.

## Manual Payment Capture & Authorization Voiding

For authorize-then-capture workflows (where a gateway places a hold on funds at checkout and funds are captured later, e.g. on dispatch), `Payment` tracks [`PaymentCaptureStatus`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Models/PaymentCaptureStatus.cs) (`Captured`, `Authorized`, `Voided`), `AuthorizedAmount`, and `DateCapturedUtc`:

- **Capture funds (full or partial):** `POST /umbraco/api/v1/payments/{id}/capture` (or `IPaymentService.CapturePaymentAsync()`) captures an authorized payment through the gateway (`Stripe`, `PayPal`, `Braintree`, `WorldPay`, `Mollie`, `Quickpay`, `Revolut` where supported) or records a local manual capture (`isManualCapture: true`). Requires `Merchello.Orders.Write`.
- **Void authorization:** `POST /umbraco/api/v1/payments/{id}/void` (or `IPaymentService.VoidAuthorizationAsync()`) releases an uncaptured authorization before settlement (`isManualVoid: true` for local-only recording). Requires `Merchello.Orders.Write`.
- Authorized-only payments are reflected in `PaymentStatusDetails.TotalAuthorized` without counting as settled `TotalPaid` until captured, and cannot be refunded until captured.

See [Built-in Payment Providers](payment-providers.md) for per-provider webhook URLs and events, and [Webhook API](../api/webhook-api.md) for contract details.

## Multi-Currency Rules

See [Multi-Currency Overview](../multi-currency/multi-currency-overview.md) for full math. When working with payments:

- Invoices store amounts in **both** presentment currency (charged to the customer) and store currency (`*InStoreCurrency` for reporting).
- `PricingExchangeRate`, `PricingExchangeRateSource`, and `PricingExchangeRateTimestampUtc` are locked at invoice creation and reused by all edits, payments, and refunds.
- `PricingExchangeRate` is stored **presentment-to-store** (for example, `1.25` means `1 GBP = 1.25 USD`): invoice creation divides store amounts (`storeAmount / rate`) to get presentment amounts; reporting multiplies presentment amounts (`presentmentAmount * rate`) into `*InStoreCurrency`. Storefront display multiplies by `StorefrontDisplayContext.ExchangeRate` (store-to-presentment).
- Always pass `InvoiceTotalInStoreCurrency` and `StoreCurrencyCode` to `CalculatePaymentStatus` when available.
- Provider settlement fields (`Payment.SettlementCurrencyCode`, `SettlementAmount`, `SettlementExchangeRate`, `SettlementExchangeRateSource`) are informational only and never drive balance math.

!!! warning "Never charge from display amounts"
    Display currency calculations are for storefront presentation only. Always charge the authoritative amount locked on the invoice.

## IPaymentService Reference

Full interface: [`IPaymentService.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Interfaces/IPaymentService.cs).

| Category | Method | Purpose |
|----------|--------|---------|
| Processing | `CreatePaymentSessionAsync(CreatePaymentSessionParameters)` | Create provider session (rate-limited: 10/min per invoice) |
| Processing | `ProcessPaymentAsync(ProcessPaymentRequest)` | Confirm payment after client interaction and record it |
| Processing | `RecordPaymentAsync(RecordPaymentParameters)` | Persist a payment (from webhook, return URL, or saved charge) |
| Capture & Void | `CapturePaymentAsync(CapturePaymentParameters)` | Capture an authorized payment (full/partial) via provider or manually |
| Capture & Void | `VoidAuthorizationAsync(VoidPaymentParameters)` | Void/release an uncaptured authorization via provider or manually |
| Reconciliation | `RecordPaymentFailureAsync`, `RecordWebhookRefundAsync`, `RecordPaymentDisputeAsync` | Reconcile async gateway failures, external dashboard refunds, and chargeback disputes |
| Refunds | `ProcessRefundAsync(ProcessRefundParameters)` | Refund via provider and record negative child `Payment` |
| Refunds | `PreviewRefundAsync(PreviewRefundParameters)` | Calculate refundable/requested amounts and provider capabilities |
| Refunds | `RecordManualRefundAsync(RecordManualRefundParameters)` | Record an externally processed refund |
| Queries | `GetPaymentsForInvoiceAsync(invoiceId)` | Load all payments (with child refunds) for an invoice |
| Queries | `GetPaymentAsync(paymentId)` | Load a single payment by ID |
| Queries | `GetPaymentByTransactionIdAsync(txnId)` | Lookup payment by provider transaction ID |
| Queries | `GetInvoicePaymentStatusAsync(invoiceId)` | Load payments and compute `InvoicePaymentStatus` |
| Queries | `CalculatePaymentStatus(CalculatePaymentStatusParameters)` | Sync status and balance calculation from loaded payments |
| Backoffice | `RecordManualPaymentAsync(RecordManualPaymentParameters)` | Record offline cash, check, or bank transfer payment |
| Backoffice | `BatchMarkAsPaidAsync(BatchMarkAsPaidParameters)` | Mark multiple invoices paid in one call ([Manual Orders](../orders/manual-orders.md)) |

## Notifications

Handlers execute in ascending `[NotificationHandlerPriority(N)]` order (default `1000`). Side-effect handlers (emails, webhooks, analytics) should catch and log errors rather than rethrowing so a transient downstream error does not roll back payment recording. See [Notification System](../notifications/notification-system.md).

| Notification | Cancelable | Built-in Handlers / Topics |
|--------------|------------|----------------------------|
| `PaymentCreatingNotification` | Yes | Pre-save validation or modification before a payment row is inserted |
| `PaymentCreatedNotification` | No | `DigitalProductPaymentHandler` (1500), `AbandonedCheckoutConversionHandler` (1500), `FulfilmentOrderSubmissionHandler` (1800), `PaymentPostPurchaseHandler` (1900), `InvoiceTimelineHandler` (2000), emails (`payment.created`, `invoice.paid`), webhook (`invoice.paid`) |
| `PaymentRefundingNotification` | Yes | Pre-refund validation before calling the provider |
| `PaymentRefundedNotification` | No | `InvoiceTimelineHandler` (2000), emails (`payment.refunded`, `invoice.refunded`), webhook (`invoice.refunded`) |
| `PaymentCapturingNotification` / `PaymentCapturedNotification` | Yes / No | Pre-capture validation and post-capture timeline/fulfilment handling |
| `PaymentVoidingNotification` / `PaymentVoidedNotification` | Yes / No | Pre-void validation and post-void timeline logging |
| `PaymentFailedNotification` | No | Failed/cancelled payment reconciliation and invoice timeline logging |
| `PaymentDisputeOpenedNotification` / `PaymentDisputeResolvedNotification` | No | `PaymentDisputeOrderHoldHandler` (1600, auto-holds unshipped orders on dispute open) and `InvoiceTimelineHandler` (2000) |

## Provider Interface Summary

Providers implement [`IPaymentProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/Interfaces/IPaymentProvider.cs) (extend `PaymentProviderBase` for sensible defaults) and are auto-discovered by `ExtensionManager`:

| Required / Optional | Methods | `PaymentProviderBase` Default |
|---------------------|---------|-------------------------------|
| **Required** | `Metadata`, `GetAvailablePaymentMethods()`, `CreatePaymentSessionAsync()`, `ProcessPaymentAsync()` | Must implement |
| Configuration | `GetConfigurationFieldsAsync()`, `ConfigureAsync()` | Empty list / stores `Configuration` |
| Express checkout | `GetExpressCheckoutClientConfigAsync()`, `ProcessExpressCheckoutAsync()` | `null` / "not supported" |
| Capture & refunds | `CapturePaymentAsync()`, `RefundPaymentAsync()` | "Not supported" |
| Webhooks & testing | `ValidateWebhookAsync()`, `ProcessWebhookAsync()`, `GetWebhookEventTemplatesAsync()`, `GenerateTestWebhookPayloadAsync()` | `false` / "not supported" / empty / `"{}"` |
| Payment links | `CreatePaymentLinkAsync()`, `DeactivatePaymentLinkAsync()` | "Not supported" / `false` |
| Vaulting | `CreateVaultSetupSessionAsync()`, `ConfirmVaultSetupAsync()`, `ChargeVaultedMethodAsync()`, `DeleteVaultedMethodAsync()` | "Not supported" / `false` |

## Where to Go Next

1. **Choose and configure a gateway:** Follow [Built-in Payment Providers](payment-providers.md) to pick a provider, set up test credentials, test webhooks locally, and go live.
2. **Handle post-order payments:** Read [Refunds](refunds.md) for gateway and manual refunds, [Payment Links and Invoice Reminders](payment-links.md) for shareable pay URLs, and [Saved Payment Methods](saved-payment-methods.md) for card vaulting.
3. **Wire custom storefront flows:** See [Checkout Flow](../checkout/checkout-flow.md), [Express Checkout](../checkout/express-checkout.md), and [Checkout API](../checkout/checkout-api.md).
4. **Build a custom gateway:** Follow the step-by-step guide in [Creating Payment Providers](../extending/creating-payment-providers.md).
