---
description: Understand Merchello's three-layer payment architecture, checkout integration modes, webhook deduplication, capture/void, payment status calculation, and multi-currency rules.
---

# Payment System Overview

Merchello separates payments into three layers so gateways, wallets, and offline B2B flows swap cleanly without rewriting checkout:

1. **Payment Provider (`IPaymentProvider`):** Gateway plugin talking to external APIs, rendering/redirecting UI, and verifying webhooks across **18 built-in providers** ([Built-in Payment Providers](payment-providers.md)).
2. **Payment Methods:** Individual checkout options (Cards, Apple Pay, PayPal, iDEAL, Purchase Order, etc.) toggled, labeled, and ordered in **Merchello → Configuration → Providers → Payments** (with optional per-method `PaymentFeeType` fees).
3. **Payment Lifecycle (`IPaymentService`):** Central orchestration for invoice creation, exchange-rate locking, idempotent recording, capture/void, refunds, disputes, and status calculation ([`IPaymentService.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Interfaces/IPaymentService.cs)).

!!! warning "Single source of truth for payment status"
    Never recompute payment status, refund totals, or balance due in controllers, views, or JS. Always call `IPaymentService.CalculatePaymentStatus()` (sync, over loaded payments) or `GetInvoicePaymentStatusAsync()` (async, loads from DB).

## Integration Modes (`PaymentIntegrationType`)

| Mode | Experience & PCI Scope | Built-In Examples |
|------|------------------------|-------------------|
| `HostedFields` | Provider card iframes embedded inline (**SAQ A / A-EP**) | Stripe Payment/Card Elements, Braintree Hosted Fields, WorldPay Access Checkout, Opayo Pi v1 Drop-in |
| `Widget` | Branded wallet button/sheet, often one-tap Express (**SAQ A**) | Apple Pay, Google Pay, PayPal Buttons, Shop Pay, Braintree EU local methods |
| `Redirect` | Hosted gateway page returning to `/checkout/return` (**SAQ A**) | Stripe Checkout, Mollie, Quickpay, Revolut, Amazon Pay, Buckaroo, Nets Easy, Kustom, Klarna, TrueLayer |
| `DirectForm` | Server-defined form/internal tender (zero card data; invoice deferred until submit unless `RequiresInvoiceBeforeSession = true`, which creates/reuses the unpaid invoice up front so invoice-bound instructions receive the real `InvoiceId`, balance due, and currency) | Purchase Order (`purchaseorder`), Gift Card (`gift-card`), Zero-Value (`zero`), Manual (`manual`) |

## End-to-End Payment Flow

Storefront endpoints live under `/api/merchello/checkout/*` ([Checkout API Reference](../api/checkout-api.md), [`CheckoutPaymentsApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutPaymentsApiController.cs)):

```mermaid
flowchart TB
    Start["Shopper clicks Pay"] --> Init["POST /api/merchello/checkout/pay<br/>Creates or reuses unpaid Invoice (deferred for DirectForm unless RequiresInvoiceBeforeSession = true)<br/>Locks PricingExchangeRate + calls provider.CreatePaymentSessionAsync()"]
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
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-provider-payments/edit/payments</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Payment Providers Hub](../assets/screenshots/backoffice-providers-payments.png){ loading=lazy }

<figcaption><strong>Payment Providers Hub:</strong> Drag to reorder checkout payment methods, preview shopper checkout, test connections, and simulate webhooks across all 18 built-in providers.</figcaption>
</figure>

- **Webhooks are essential:** Never rely solely on `/checkout/return`—buyers close tabs or use async bank methods. Configuring `/umbraco/merchello/webhooks/payments/{providerAlias}` (or `/{providerAlias}/{storeKey}` for store-scoped overrides) guarantees reconciliation and safely deduplicates against return-URL callbacks.
- **Digital-only invoices:** When fully paid, `DigitalProductPaymentHandler` (priority `1500` on `PaymentCreatedNotification`) generates HMAC download links and completes the order automatically ([Digital Products](../products/digital-products.md)).

## Unconfirmed Payments { #unconfirmed-payments }

Sometimes a gateway takes a payment but the reply never arrives (a timeout, a dropped connection, or a server error). Merchello treats this as **unknown**, not as a decline:

- The customer is told they may have been charged and to check with their bank before trying again. The API returns `status: "unconfirmed"`.
- The Pay button stays locked until the customer chooses **Pay another way**. A retry for the same order uses the same idempotency key, so a payment that did go through is found and not repeated. It stays unknown until the gateway says what became of it: an error about the retry does not count as a decline.
- Meanwhile the order can't be paid a second time, not from another tab or device, and not when you cancel the invoice. After 15 minutes the customer can pay another way, after a warning that both payments could go through.
- Gift cards used in the order stay redeemed, and the unpaid invoice is kept so the webhook can still complete it.
- The invoice gets an internal note naming the gateway and, when known, the reference to look up there.

The gateway's webhook normally settles the order within minutes. If the invoice still shows the note and no payment, look it up in the gateway's dashboard. Opayo, and Braintree cards, send no webhook for a new payment, so always check those by hand.

The same applies when the gateway took the money but the order could not be saved, for example during a database outage. A retry then saves that payment and does not charge again. If the server restarted in between, the payment is in the log as a critical error with its transaction ID.

### When staff must settle a payment

With a saved card at Stripe, a customer can retry after changing their details, for example the postcode. Merchello then asks Stripe about the first payment and uses it if it went through. If Stripe can't show that payment, checkout takes no other payment for the order, and the customer is asked to contact you. The invoice note names what to look for in Stripe:

- **It was paid:** record the payment on the invoice.
- **It was not paid:** cancel the invoice. The customer can then pay again.

If a gateway reports a second payment for one order, both are recorded and the invoice gets a note to refund one.

## Payment Method Fees & Fee Waivers

Attach optional fixed or percentage surcharges per payment method (for example, corporate card handling fees or COD fees) under **Merchello → Configuration → Providers → Payments → Methods**, or via `PUT /umbraco/api/v1/payment-providers/{id}/methods/{alias}` (`UpdatePaymentMethodSettingDto`):

| Field (`PaymentMethodSetting`) | Purpose |
| --- | --- |
| `FeeType` (`PaymentFeeType`) | `None` (`0`), `FixedAmount` (`1`, in store currency), or `Percentage` (`2`, % of order amount) |
| `FeeAmount` (`decimal?`) | Fixed store-currency amount or percentage value |
| `FeeTaxGroupId` (`Guid?`) | Optional Tax Group applied to the payment fee line item |
| `FeeSku` (`string?`) | Optional accounting SKU stamped on the generated `LineItemType.PaymentFee` (`50`) row |

Checkout payment options (`PaymentMethodDto`) automatically expose `displayFeeAmount` and `formattedFeeLabel` in the shopper's currency. Where the store shows prices including tax, the fee in the checkout (beside the method and in the order summary) includes its tax as well; where tax has its own row, it does not. To waive or discount a payment fee for specific segments or spend thresholds, configure a discount with `DiscountRewardType.PaymentFee` (`10`) ([Composable Discount Engine](../discounts/discounts-overview.md)).

## Payment Status (`CalculatePaymentStatus`)

Synchronous in-memory calculation returning [`PaymentStatusDetails`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Models/PaymentStatusDetails.cs):

| Property | Description |
|----------|-------------|
| `Status` / `StatusDisplay` | `InvoicePaymentStatus` (`Unpaid`, `AwaitingPayment`, `Authorized`, `PartiallyPaid`, `Paid`, `PartiallyRefunded`, `Refunded`, `ChargedBack`) and human label |
| `TotalPaid` / `*InStoreCurrency` | Sum of successful captured `PaymentType.Payment` rows |
| `TotalAuthorized` / `*InStoreCurrency` | Sum of successful uncaptured authorized rows awaiting capture or void |
| `TotalRefunded` / `*InStoreCurrency` | Sum of `Math.Abs(Amount)` across successful refund rows (positive) |
| `TotalChargedBack` / `*InStoreCurrency` | Sum of `Math.Abs(Amount)` across successful lost-chargeback (`PaymentType.Chargeback`) ledger debits (positive) |
| `NetPayment`, `BalanceDue`, `CreditDue` *(+ `*InStoreCurrency`)* | `TotalPaid - TotalRefunded - TotalChargedBack`, remaining balance (clamped `>= 0`), and overpayment (`>= 0`) |
| `RefundedNotOwed` | The refunded money that is not asked for again and so is not in `BalanceDue`: `BalanceDue = InvoiceTotal - NetPayment - RefundedNotOwed` |
| `HasActiveDispute`, `MaxRiskScore`, `MaxRiskScoreSource`, `RiskLevel` | Open chargeback flag + highest fraud score (0–100: `high >= 75`, `medium >= 50`, `low >= 25`, `minimal < 25`) |

```csharp
var details = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
{
    Payments = payments, InvoiceTotal = invoice.Total, CurrencyCode = invoice.CurrencyCode,
    InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency, StoreCurrencyCode = invoice.StoreCurrencyCode
});
var status = await paymentService.GetInvoicePaymentStatusAsync(invoiceId, ct); // async DB load
```

## Idempotency, Webhooks & Capture / Void { #idempotency-webhooks-capture-void }

- **Idempotency & deduplication:** Every custom payment flow must preserve `Payment.IdempotencyKey` and `Payment.WebhookEventId`. `IPaymentIdempotencyService` checks the DB + 5-minute in-flight marker; `RecordPaymentAsync` deduplicates on `IdempotencyKey`, `WebhookEventId`, and `TransactionId` with DB unique-constraint fallback.
- **Incoming webhooks (`POST /umbraco/merchello/webhooks/payments/{providerAlias}`):** [`PaymentWebhookController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/PaymentWebhookController.cs) enforces 60 req/min per provider+IP (`429`), resolves providers with `requireEnabled: false` (handling raw JSON and Braintree form payloads), fails closed via `ValidateWebhookAsync()` (`400` for a bad signature, `500` when a genuine event can't be processed so the gateway retries), deduplicates via `IWebhookSecurityService`, and reconciles `PaymentCompleted` (honouring `Authorized` vs `Captured`), `PaymentFailed`/`PaymentCancelled`, `RefundCompleted` (external gateway refunds), `RefundFailed` (refunds that fail after being accepted), `DisputeOpened`/`DisputeResolved` (`PaymentDisputeOrderHoldHandler` at priority `1600` auto-holds unshipped orders; resolving as `"lost"` records an idempotent negative `PaymentType.Chargeback` child debit, transitions status to `ChargedBack` when net payment `<= 0` or `PartiallyPaid` when partial, revokes digital downloads, takes back the purchased gift cards the kept money does not cover via `GiftCardRefundClawbackHandler`, and deducts from net sales), and `Subscription*` events. See [Webhook API](../api/webhook-api.md).
- **Backoffice Order Detail dispute & chargeback guards:** Order Detail surfaces gateway dispute status/reason and lost-chargeback alert banners, shows **Charged Back** amounts separately from **Already Refunded** in the refund modal, and hides/blocks payment link generation, **Record Payment**, and **Create Return** actions while an invoice has an active dispute or lost chargeback.
- **Capture & Void (`PaymentCaptureStatus`: `Captured`, `Authorized`, `Voided`):**
  - `POST /umbraco/api/v1/payments/{id}/capture` (`CapturePaymentAsync`): full/partial gateway capture across supported providers (`Stripe`, `PayPal`, `Braintree`, `WorldPay`, `Amazon Pay`, `Mollie`, `Quickpay`, `Revolut`, `Buckaroo`, `Nets Easy`, `Opayo`, `Kustom`, `Klarna`) or local recording (`isManualCapture: true`). Requires `Merchello.Orders.Write`.
    - A capture never takes more than the order still owes. Without an amount it takes the authorized amount, or what is owed if that is less. **Mark Captured** only records what your provider took already, so it accepts a higher amount and the order then shows as overpaid.
    - Merchello releases the rest of the authorization where the provider offers that. Otherwise it stays reserved on the customer's card until the authorization expires, and the order says so.
    - If the provider's answer is lost, capture again. Merchello first asks the provider what was taken, so the customer is not charged twice. If nothing was taken, the capture is sent again, but only 15 minutes after the last try, because until then the first one can still be processed. The same goes for another amount and for a void. Trying more often does not make the wait longer.
    - If the provider cannot say what was taken, look there. If the money was captured, use **Mark Captured**. If it was not, capture or void it at the provider and then record that here with **Mark Captured** or **Mark as Voided**.
    - `idempotencyKey`: a second request with the same key returns the first capture.
  - `POST /umbraco/api/v1/payments/{id}/void` (`VoidAuthorizationAsync`): releases uncaptured authorizations (`isManualVoid: true` for local recording). Requires `Merchello.Orders.Write`.
  - Authorized-only amounts appear in `TotalAuthorized` (not `TotalPaid`) and cannot be refunded until captured.
- **Multi-currency invariant:** Always charge the authoritative invoice presentment amount derived from the locked presentment-to-store `PricingExchangeRate` (never display-currency estimates) and pass `InvoiceTotalInStoreCurrency` / `StoreCurrencyCode` to `CalculatePaymentStatus`. Settlement fields (`SettlementCurrencyCode`, `SettlementAmount`, `SettlementExchangeRate`) are informational only ([Multi-Currency Overview](../multi-currency/multi-currency-overview.md)).

## `IPaymentService` Summary

| Category | Key Methods |
|----------|-------------|
| **Checkout & recording** | `CreatePaymentSessionAsync` (rate-limited 10/min/invoice), `ProcessPaymentAsync`, `RecordPaymentAsync`, `RecordManualPaymentAsync`, `BatchMarkAsPaidAsync` |
| **Capture & void** | `CapturePaymentAsync`, `VoidAuthorizationAsync` |
| **Reconciliation** | `RecordPaymentFailureAsync`, `RecordWebhookRefundAsync`, `RecordWebhookRefundFailureAsync`, `RecordPaymentDisputeAsync` |
| **Refunds** | `ProcessRefundAsync`, `PreviewRefundAsync`, `RecordManualRefundAsync` ([Refunds](refunds.md)) |
| **Queries** | `GetPaymentsForInvoiceAsync`, `GetPaymentAsync`, `GetPaymentByTransactionIdAsync`, `GetInvoicePaymentStatusAsync`, `CalculatePaymentStatus` |

## Notifications

Handlers run in ascending `[NotificationHandlerPriority(N)]` order (default `1000`); side-effect handlers must catch/log and never rethrow ([Notification System](../notifications/notification-system.md)):

| Notification | Cancelable | Built-In Handlers / Topics |
|--------------|------------|----------------------------|
| `PaymentCreatingNotification` | Yes | Pre-save validation/modification |
| `PaymentCreatedNotification` | No | `DigitalProductPaymentHandler` (1500), `AbandonedCheckoutConversionHandler` (1500), `GiftCardPurchaseFulfilmentHandler` / `SubscriptionCheckoutHandler` (1550), `PaymentPostPurchaseHandler` (1700), `FulfilmentOrderSubmissionHandler` (1800), `PaymentLinkLifecycleHandler` (1900), `InvoiceTimelineHandler` (2000), emails (`payment.created`, `invoice.paid`), webhook (`invoice.paid`) |
| `InvoicePaidByEditNotification` | No | An edit or a discount lowered the total to what was already paid. Starts the same work as a payment that completes the invoice |
| `PaymentRefundingNotification` / `PaymentRefundedNotification` | Yes / No | Pre-refund validation; timeline (2000), emails (`payment.refunded`, `invoice.refunded`), webhook (`invoice.refunded`) |
| `PaymentCapturingNotification` / `PaymentCapturedNotification` | Yes / No | Pre-capture validation; timeline, subscriptions, fulfilment, `PaymentLinkLifecycleHandler` (1900) |
| `PaymentVoidingNotification` / `PaymentVoidedNotification` | Yes / No | Pre-void validation; timeline logging |
| `PaymentFailedNotification` | No | Failure reconciliation and timeline logging |
| `PaymentDisputeOpenedNotification` / `PaymentDisputeResolvedNotification` | No | `GiftCardRefundClawbackHandler` (1560, suspends on dispute open / when it ends, gives back and issues the cards the kept money covers, and takes back the others), `PaymentDisputeOrderHoldHandler` (1600, auto-holds unshipped orders), and timeline (2000) |

## Extending with Custom Gateways

Implement `IPaymentProvider` (extending `PaymentProviderBase`, plus optional `ISubscriptionPaymentProvider` for recurring billing)—`ExtensionManager` discovers providers automatically. See [Creating Payment Providers](../extending/creating-payment-providers.md) for the full contract and method reference.

## Next Steps

- [Built-in Payment Providers](payment-providers.md) · [Refunds](refunds.md) · [Payment Links & Reminders](payment-links.md) · [Saved Payment Methods](saved-payment-methods.md)
- [Checkout Flow](../checkout/checkout-flow.md) · [Express Checkout](../checkout/express-checkout.md) · [Checkout API Reference](../api/checkout-api.md)
