---
description: Issue full or partial gateway refunds, record manual refunds in the backoffice or API, and check refund capabilities across all 10 payment providers.
---

# Refunds

[`IPaymentService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Interfaces/IPaymentService.cs) handles gateway refunds, manual (accounting-only) refund recording, and pre-refund balance previews.

## Provider Refund vs Manual Refund

Choose the right refund mode before issuing a refund:

| Mode | When to Use It | Calls Gateway? |
|------|----------------|----------------|
| **Provider Refund** | You want Merchello to send money back to the customer's card or wallet via the payment provider API (Stripe, PayPal, Braintree, WorldPay, Mollie, Quickpay, Revolut, or Shop Pay with `adminAccessToken`). | **Yes** |
| **Manual Refund** | Money was already returned outside Merchello (for example, directly in the Stripe/Amazon Pay dashboard, by bank transfer, or cash in-store), or the original payment used a provider without API refund support (Amazon Pay, Manual). | **No** (accounting record only) |

!!! warning "What a refund does (and does not) do"
    A refund records a negative child `Payment` row, updates the invoice's payment status and balance due, logs a timeline event, and fires `PaymentRefundedNotification` (triggering refund emails and webhooks).

    A refund does **not** automatically restock inventory, cancel active shipments, or cancel a 3PL fulfilment order. If the customer cancelled before dispatch or returned physical goods, adjust stock or cancel fulfilment separately.

## Refunding in the Backoffice

1. Open **Merchello > Orders** and select the order/invoice.
2. Locate the recorded payment in the payments section and click **Refund**.
3. Choose whether to refund via the **Provider** (default when supported) or record a **Manual Refund**.
4. Enter either a **Full** refund or a **Partial** amount (or percentage); the modal previews the exact remaining refundable balance via `PreviewRefundAsync`.
5. Enter a **Reason** (required; shown in the order timeline and sent to supported gateways) and confirm.

## Provider Refund Support

Disabled providers can still refund existing payments (`requireEnabled: false`). Fall back to a manual refund only when the provider is uninstalled, `manual`, or does not support API refunds.

| Provider | Full Refund | Partial Refund | Notes |
|----------|-------------|----------------|-------|
| **Stripe** | Yes | Yes | Stripe Refunds API |
| **PayPal** | Yes | Yes | PayPal Payments V2 API |
| **Braintree** | Yes | Yes | Braintree Transaction API |
| **WorldPay** | Yes | Yes | Access Worldpay API |
| **Mollie** | Yes | Yes | Mollie Payments API v2 Refunds |
| **Quickpay** | Yes | Yes | Quickpay API v10 Refund endpoint |
| **Revolut** | Yes | Yes | Revolut Merchant API Refund endpoint |
| **Shop Pay** | Yes | Yes | Shopify Admin GraphQL `refundCreate`; requires `adminAccessToken` (`read_orders`, `write_orders`) |
| **Amazon Pay** | No | No | Refund in the Amazon Pay Dashboard, then record a manual refund |
| **Manual** | Yes | Yes | Accounting record only (no gateway call) |

## Processing a Provider Refund in Code

Use [`ProcessRefundParameters`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Parameters/ProcessRefundParameters.cs) (`Reason` is required):

```csharp
var result = await paymentService.ProcessRefundAsync(
    new ProcessRefundParameters
    {
        PaymentId = originalPaymentId,
        Amount = 25.00m,                      // null = full remaining refundable amount (0 fails validation)
        Reason = "Customer return",           // required
        IdempotencyKey = "refund-order-123"   // optional; prevents duplicate refunds on retry
    },
    ct);
```

Processing flow:

1. Load the original payment (rejects refunding a refund or amounts exceeding the remaining refundable balance).
2. Publish cancelable `PaymentRefundingNotification`.
3. Resolve the provider (`requireEnabled: false`) and verify `Metadata.SupportsRefunds` / `SupportsPartialRefunds`.
4. Call `provider.RefundPaymentAsync()`.
5. Persist a child `Payment` with `ParentPaymentId = originalPaymentId`, `PaymentType = Refund` or `PartialRefund`, and **negative** `Amount` / `AmountInStoreCurrency` (`-refundAmount`). `CalculatePaymentStatus` sums `Math.Abs(Amount)` into positive `TotalRefunded`.
6. Publish `PaymentRefundedNotification` (dispatches email topics `payment.refunded` and `invoice.refunded`, and webhook topic `invoice.refunded`).

Multiple partial refunds are supported against the same payment up to the original payment amount when `Metadata.SupportsPartialRefunds` is `true`. Pass `Amount = null` for a full refund of the remaining refundable balance.

## Preview Before Refunding

Preview refundable balances and provider capabilities before committing:

```csharp
var preview = await paymentService.PreviewRefundAsync(
    new PreviewRefundParameters
    {
        PaymentId = originalPaymentId,
        Amount = 25.00m,     // exact amount, or...
        Percentage = null    // ...0-100 of refundable amount (takes precedence over Amount)
    },
    ct);
```

Returns `CrudResult<`[`RefundPreviewDto`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Dtos/RefundPreviewDto.cs)`>` (if both `Amount` and `Percentage` are `null`, defaults to the full refundable amount; rounded via `ICurrencyService` and clamped to `RefundableAmount`):

| Property | Description |
|----------|-------------|
| `PaymentId`, `ProviderAlias`, `CurrencyCode` | Target payment, provider alias, and ISO currency code |
| `RefundableAmount`, `RequestedAmount` | Max still refundable (original minus prior refunds) and calculated refund amount |
| `FormattedRefundableAmount`, `FormattedRequestedAmount` | Currency-formatted display strings |
| `SupportsRefund`, `SupportsPartialRefund` | Provider capability flags |

## Recording a Manual Refund

Record externally processed refunds via [`RecordManualRefundParameters`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Parameters/RecordManualRefundParameters.cs) (keyed off the original **payment**, not the invoice):

```csharp
var result = await paymentService.RecordManualRefundAsync(
    new RecordManualRefundParameters
    {
        PaymentId = originalPaymentId,              // required
        Amount = 50.00m,                            // required, must be > 0
        Reason = "Refunded via Amazon Pay Dashboard" // required
    },
    ct);
```

Creates the negative refund row and publishes `PaymentRefundedNotification` without calling the gateway.

## Backoffice API

Exposed by [`PaymentsApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/PaymentsApiController.cs) (requires `Merchello.Payments.Refund` permission):

### Role-Based Refund Caps

Umbraco User Groups can enforce a store-currency **Refund Cap** (`MerchelloRefundCap` granular permission; see [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md#store-currency-refund-caps)):

- **Preview check:** `POST /umbraco/api/v1/payments/{paymentId}/preview-refund` populates `requestedAmountInStoreCurrency`, `storeCurrencyCode`, `storeCurrencySymbol`, `userMaxRefundAmount`, `enforceRefundCapPerInvoice`, `existingRefundedInStoreCurrency`, `isRefundLimitExceeded`, and `refundLimitExceededReason` on `RefundPreviewDto`.
- **Server-side enforcement:** `POST /umbraco/api/v1/payments/{paymentId}/refund` evaluates `IRefundAuthorizationService` before contacting any payment gateway. If the refund exceeds the caller's cap (either per-refund or cumulatively across prior refunds on the same invoice when `EnforcePerInvoiceCumulative` is enabled), Merchello returns **`403 Forbidden`** with a `ProblemDetails` payload containing `requestedAmountInStoreCurrency`, `existingRefundedInStoreCurrency`, `maxRefundAmount`, `storeCurrencyCode`, and `enforcePerInvoiceCumulative`.

### Process Refund (Provider or Manual)

`POST /umbraco/api/v1/payments/{paymentId}/refund`

```json
{
  "amount": 25.00,
  "reason": "Customer return",
  "isManualRefund": false
}
```

- `amount`: omit or pass `null` for a full remaining refund (`0` only resolves to full refund when `isManualRefund: true`; for provider refunds, `0` returns `400 Bad Request`).
- `reason`: required, max 1000 chars.
- `isManualRefund`: set `true` to record without calling the provider.

### Preview Refund

`POST /umbraco/api/v1/payments/{paymentId}/preview-refund`

```json
{
  "amount": 25.00,
  "percentage": null
}
```

Returns `RefundPreviewDto`. `percentage` (0–100) takes precedence over `amount`.

## Payment Status After Refunds

Status is always derived by `IPaymentService.CalculatePaymentStatus()`:

| Scenario | Resulting Status |
|----------|------------------|
| Full refund of paid amount (`NetPayment <= 0`) | `Refunded` |
| Partial refund (`TotalRefunded > 0` and `0 < NetPayment < TotalPaid`) | `PartiallyRefunded` |
| Multiple partial refunds totaling full paid amount | `Refunded` |
| Refund on a partially-paid invoice | `PartiallyRefunded` if `NetPayment > 0`, else `Refunded` |

## Error Handling

Refund methods return `CrudResult<Payment>`:

```csharp
var result = await paymentService.ProcessRefundAsync(parameters, ct);
if (!result.Success)
{
    var errors = result.Messages
        .Where(m => m.ResultMessageType == ResultMessageType.Error);
    // Common errors: payment not found, amount exceeds refundable, provider lacks refund support, gateway error
}
```

!!! warning "Reconciling failed local saves"
    If the gateway refund succeeds but saving the Merchello record fails, reconcile with `RecordManualRefundAsync` (or `isManualRefund: true`) rather than retrying the provider refund.

## Next Steps

- [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md): configuring per-group refund permissions and store-currency refund caps
- [Payment System Overview](payment-system-overview.md): payment status, capture/void, idempotency, and `IPaymentService`
- [Built-in Payment Providers](payment-providers.md): per-provider setup and Shop Pay `adminAccessToken` config
- [Orders Overview](../orders/orders-overview.md): how refunds appear on invoices and statements
- [Inventory and Stock](../products/inventory-and-stock.md): adjusting stock after a return or cancellation
