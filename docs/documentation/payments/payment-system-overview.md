# Payment System Overview

Merchello uses a provider-based payment architecture: gateway plugins (`IPaymentProvider`) handle provider-specific protocols while [`IPaymentService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Interfaces/IPaymentService.cs) owns the payment lifecycle — sessions, recording, deduplication, refunds, and status.

!!! warning "Single source of truth"
    Never recompute payment status, refund totals, or balance due in controllers, views, or JS. Call [`IPaymentService.CalculatePaymentStatus`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Interfaces/IPaymentService.cs#L114) (sync, on loaded payments) or `GetInvoicePaymentStatusAsync` (async, loads payments). See [Architecture Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/architecture.md).

## Key Concepts

- **Payment providers** implement [`IPaymentProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/Interfaces/IPaymentProvider.cs) (or extend `PaymentProviderBase`), declare capabilities and methods, and are auto-discovered by `ExtensionManager`. See [Creating Payment Providers](../extending/creating-payment-providers.md).
- **Payment methods** are individual options exposed by a provider (for example, Stripe exposes Cards, Apple Pay, Google Pay, Link, Amazon Pay, PayPal, and Klarna). Each method specifies an `IntegrationType`:

| Integration Type | Frontend Behavior |
|------------------|-------------------|
| `Redirect` | Customer redirects to the provider's hosted payment page |
| `HostedFields` | Provider SDK renders card fields inside iframes on the checkout page (e.g., Stripe Elements, Braintree Hosted Fields) |
| `Widget` | Provider renders an embedded button/widget (e.g., PayPal Buttons, Apple Pay, Google Pay) |
| `DirectForm` | Checkout renders simple form fields (e.g., Purchase Order number); invoice creation is deferred until form submission |

- **Payment sessions** represent a single payment attempt: create or reuse an unpaid invoice (locking the multi-currency exchange rate snapshot; deferred for `DirectForm`), call `CreatePaymentSessionAsync()` to obtain frontend config/redirect URL/form fields, then record the outcome via `ProcessPaymentAsync()` or webhook.

## Payment Flow

Storefront payment endpoints live under `/api/merchello/checkout/*` (see [Checkout API](../checkout/checkout-api.md), implemented in [`CheckoutPaymentsApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutPaymentsApiController.cs)):

```text
Customer clicks "Pay"
  └─ POST /api/merchello/checkout/pay (InitiatePaymentDto)
       ├─ CheckoutPaymentsOrchestrationService creates/reuses unpaid invoice (deferred for DirectForm)
       ├─ Invoice locks PricingExchangeRate + source + timestamp
       ├─ IPaymentService.CreatePaymentSessionAsync -> provider.CreatePaymentSessionAsync
       └─ Returns PaymentSessionResultDto { integrationType, clientSecret, clientToken,
                                            sdkConfiguration, javaScriptSdkUrl, adapterUrl,
                                            redirectUrl, formFields }
  └─ Frontend completes payment UI per integrationType
  └─ Confirmation:
       ├─ HostedFields/Widget : POST /api/merchello/checkout/process-payment (or /{provider}/create-order & capture-order)
       ├─ DirectForm          : POST /api/merchello/checkout/process-direct-payment
       ├─ Redirect            : GET /api/merchello/checkout/return (rendered via /checkout/return)
       └─ Async confirmation  : POST /umbraco/merchello/webhooks/payments/{providerAlias}
            ├─ IPaymentService.RecordPaymentAsync persists Payment (deduped by IdempotencyKey, WebhookEventId, TransactionId)
            └─ Publishes PaymentCreatedNotification + deferred invoice/order notifications
  └─ Redirect to /checkout/confirmation/{invoiceId}
```

!!! note "Digital-only invoices"
    `DigitalProductPaymentHandler` (priority `1500` on `PaymentCreatedNotification`) creates download links and auto-completes orders on digital-only invoices once fully paid. See [Digital Products](../products/digital-products.md) and [Events, Jobs & Caching](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/events-jobs-caching.md).

## Payment Status

[`IPaymentService.CalculatePaymentStatus`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Interfaces/IPaymentService.cs#L114) is intentionally synchronous (in-memory only) and returns [`PaymentStatusDetails`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Models/PaymentStatusDetails.cs):

| Property | Description |
|----------|-------------|
| `Status` | [`InvoicePaymentStatus`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Models/InvoicePaymentStatus.cs): `Unpaid`, `AwaitingPayment`, `PartiallyPaid`, `Paid`, `PartiallyRefunded`, `Refunded` |
| `StatusDisplay` | Human-readable label (e.g., `"Partially Refunded"`) |
| `TotalPaid` / `TotalPaidInStoreCurrency` | Sum of successful `PaymentType.Payment` rows |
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

## Idempotency & Dedupe (Invariant)

`Payment.IdempotencyKey` and `Payment.WebhookEventId` (on [`Payment`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Models/Payment.cs)) prevent double-charges and must be preserved by every payment-recording flow.

- **Idempotency keys:** Accepted on `ProcessPaymentRequest`, `RecordPaymentParameters`, `ProcessRefundParameters`, `ProcessSavedPaymentMethodDto`, and `ChargeSavedMethodParameters`. `IPaymentIdempotencyService` checks `Payment.IdempotencyKey` in the database and holds a 5-minute in-flight marker to block concurrent retries. `RecordPaymentAsync` also checks `IdempotencyKey`, `WebhookEventId`, and `TransactionId` (with unique-constraint catch fallback for concurrent inserts).
- **Webhook event IDs:** `PaymentWebhookController` sets `Payment.WebhookEventId` from `WebhookProcessingResult.TransactionId` (fallback GUID) and deduplicates via `IWebhookSecurityService` (DB + 5-minute in-flight marker) and `GetPaymentByTransactionIdAsync`. Custom providers must return a stable `TransactionId` (or `AlreadyProcessed = true`) from `ProcessWebhookAsync`.

## IPaymentService Reference

Full interface: [`IPaymentService.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Interfaces/IPaymentService.cs).

| Category | Method | Purpose |
|----------|--------|---------|
| Processing | `CreatePaymentSessionAsync(CreatePaymentSessionParameters)` | Create provider session (rate-limited: 10/min per invoice) |
| Processing | `ProcessPaymentAsync(ProcessPaymentRequest)` | Confirm payment after client interaction and record it |
| Processing | `RecordPaymentAsync(RecordPaymentParameters)` | Persist a payment (from webhook, return URL, or saved charge) |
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

Handlers run by ascending `[NotificationHandlerPriority(N)]` (default `1000`). Side-effect handlers must catch and log — never rethrow. See [Notification System](../notifications/notification-system.md) and [Events, Jobs & Caching](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/events-jobs-caching.md).

| Notification | Cancelable | Built-in Handlers / Topics |
|--------------|------------|----------------------------|
| `PaymentCreatingNotification` | Yes | Pre-save validation/modification before a payment row is inserted |
| `PaymentCreatedNotification` | No | `DigitalProductPaymentHandler` (1500), `AbandonedCheckoutConversionHandler` (1500), `FulfilmentOrderSubmissionHandler` (1800), `PaymentPostPurchaseHandler` (1900), `InvoiceTimelineHandler` (2000), emails (`payment.created`, `invoice.paid`), webhook (`invoice.paid`) |
| `PaymentRefundingNotification` | Yes | Pre-refund validation before calling the provider |
| `PaymentRefundedNotification` | No | `InvoiceTimelineHandler` (2000), emails (`payment.refunded`, `invoice.refunded`), webhook (`invoice.refunded`) |

## Provider Interface

Providers implement [`IPaymentProvider`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Providers/Interfaces/IPaymentProvider.cs) (extend `PaymentProviderBase` for defaults):

| Required / Optional | Methods | `PaymentProviderBase` Default |
|---------------------|---------|-------------------------------|
| **Required** | `Metadata`, `GetAvailablePaymentMethods()`, `CreatePaymentSessionAsync()`, `ProcessPaymentAsync()` | Must implement |
| Configuration | `GetConfigurationFieldsAsync()`, `ConfigureAsync()` | Empty list / stores `Configuration` |
| Express checkout | `GetExpressCheckoutClientConfigAsync()`, `ProcessExpressCheckoutAsync()` | `null` / "not supported" |
| Capture & refunds | `CapturePaymentAsync()`, `RefundPaymentAsync()` | "Not supported" |
| Webhooks & testing | `ValidateWebhookAsync()`, `ProcessWebhookAsync()`, `GetWebhookEventTemplatesAsync()`, `GenerateTestWebhookPayloadAsync()` | `false` / "not supported" / empty / `"{}"` |
| Payment links | `CreatePaymentLinkAsync()`, `DeactivatePaymentLinkAsync()` | "Not supported" / `false` |
| Vaulting | `CreateVaultSetupSessionAsync()`, `ConfirmVaultSetupAsync()`, `ChargeVaultedMethodAsync()`, `DeleteVaultedMethodAsync()` | "Not supported" / `false` |

## Webhooks

Incoming provider webhooks POST to [`PaymentWebhookController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/PaymentWebhookController.cs):

```text
POST /umbraco/merchello/webhooks/payments/{providerAlias}
```

Pipeline:

1. Enforce rate limit (60 req/min per provider and IP via `IWebhookSecurityService` -> `429`).
2. Resolve provider (`requireEnabled: false`, so disabled providers still process webhooks) and parse body (supports Braintree `application/x-www-form-urlencoded` `bt_signature`/`bt_payload` and raw JSON).
3. Verify signature via `provider.ValidateWebhookAsync()` (fails closed — default returns `false`).
4. Parse event via `provider.ProcessWebhookAsync()` and deduplicate via `WebhookEventId` + `TransactionId`.
5. Record payment via `RecordPaymentAsync()` and publish deferred invoice/order notifications.

See [Built-in Payment Providers](payment-providers.md) for provider-specific events and [Webhook API](../api/webhook-api.md) for contract details.

## Multi-Currency Payments (Invariant)

See [Multi-Currency Overview](../multi-currency/multi-currency-overview.md) for full math. Payment rules:

- Invoices store amounts in **both** presentment currency (charged to customer) and store currency (`*InStoreCurrency` for reporting).
- `PricingExchangeRate`, `PricingExchangeRateSource`, and `PricingExchangeRateTimestampUtc` are locked at invoice creation and reused by all edits, payments, and refunds.
- `PricingExchangeRate` is stored **presentment-to-store** (e.g., `1.25` means `1 GBP = 1.25 USD`): invoice creation divides store amounts (`storeAmount / rate`) to get presentment amounts; reporting multiplies presentment amounts (`presentmentAmount * rate`) into `*InStoreCurrency`. Storefront display multiplies by `StorefrontDisplayContext.ExchangeRate` (store-to-presentment).
- Always pass `InvoiceTotalInStoreCurrency` and `StoreCurrencyCode` to `CalculatePaymentStatus` when available.
- Provider settlement fields (`Payment.SettlementCurrencyCode`, `SettlementAmount`, `SettlementExchangeRate`, `SettlementExchangeRateSource`) are informational only and never drive balance math.

!!! warning
    Never charge from display amounts. Always charge the invoice amount — display currency is for presentation only.

## Related

- [Built-in Payment Providers](payment-providers.md) — provider capabilities, methods, and setup
- [Refunds](refunds.md) — provider refunds, manual refunds, and previews
- [Saved Payment Methods](saved-payment-methods.md) — vaulting and off-session charging
- [Payment Links & Invoice Reminders](payment-links.md) — admin payment URLs and automated follow-ups
- [Orders Overview](../orders/orders-overview.md) — how payments attach to invoices and orders
- [Checkout API](../checkout/checkout-api.md) — storefront payment endpoints
- [Webhook API](../api/webhook-api.md) — incoming provider webhooks
- [Creating Payment Providers](../extending/creating-payment-providers.md) and [Checkout & Payments Architecture](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/subsystems/checkout-and-payments.md)
