# Refunds

[`IPaymentService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Interfaces/IPaymentService.cs) handles gateway refunds, manual (externally processed) refund recording, and refund previews.

## Refund Types

- **Provider refund:** Calls the gateway (`Stripe`, `PayPal`, `Braintree`, `WorldPay`) to reverse the charge and records a child `Payment` linked via `ParentPaymentId`.
- **Manual refund:** Records an accounting-only refund row when money was returned externally (provider dashboard, cash in-store, bank reversal) with no gateway call.

## Processing a Provider Refund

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
3. Resolve the provider (`requireEnabled: false` — disabled providers can still refund existing payments) and verify `Metadata.SupportsRefunds` / `SupportsPartialRefunds`.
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

Returns `CrudResult<`[`RefundPreviewDto`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Dtos/RefundPreviewDto.cs)`>` (if both `Amount` and `Percentage` are `null`, defaults to full refundable amount; rounded via `ICurrencyService` and clamped to `RefundableAmount`):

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
        Reason = "Refunded via Stripe Dashboard"    // required
    },
    ct);
```

Creates the negative refund row and publishes `PaymentRefundedNotification` without calling the gateway.

## Backoffice API

Exposed by [`PaymentsApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/PaymentsApiController.cs):

### Process Refund (Provider or Manual)

`POST /umbraco/api/v1/payments/{paymentId}/refund`

```json
{
  "amount": 25.00,
  "reason": "Customer return",
  "isManualRefund": false
}
```

- `amount` — omit or pass `null` for a full remaining refund (`0` only resolves to full refund when `isManualRefund: true`; for provider refunds, `0` returns `400 Bad Request`).
- `reason` — required, max 1000 chars.
- `isManualRefund` — set `true` to record without calling the provider.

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

## Provider Refund Support

Disabled providers can still refund existing payments; fall back to a manual refund only when the provider is uninstalled, `manual`, or `SupportsRefunds == false`.

| Provider | Full Refund | Partial Refund | Notes |
|----------|-------------|----------------|-------|
| Stripe | Yes | Yes | Stripe Refunds API |
| PayPal | Yes | Yes | PayPal Payments V2 API |
| Braintree | Yes | Yes | Braintree Transaction API |
| WorldPay | Yes | Yes | Access Worldpay API |
| Amazon Pay | No | No | Refund in Amazon Pay Dashboard, then record manually |
| Manual | Yes | Yes | Recording only (no gateway call) |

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

## Related

- [Payment System Overview](payment-system-overview.md) — payment status, idempotency, and `IPaymentService`
- [Built-in Payment Providers](payment-providers.md) — per-provider refund support
- [Orders Overview](../orders/orders-overview.md) — how refunds appear on invoices and statements
