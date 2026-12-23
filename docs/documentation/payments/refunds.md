---
description: Issue full or partial gateway refunds, record manual refunds in the backoffice or API, enforce RBAC refund caps, and check capabilities across all 18 payment providers.
---

# Refunds

[`IPaymentService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Payments/Services/Interfaces/IPaymentService.cs) handles gateway refunds, manual (accounting-only) refund recording, and pre-refund balance previews.

## Provider Refund vs. Manual Refund

| Mode | When to Use | Calls Gateway? |
|------|-------------|----------------|
| **Provider Refund** | Return money directly via provider API (all supported gateways below, plus Gift Card balance credits) | **Yes** |
| **Manual Refund** | Money was already returned outside Merchello (gateway dashboard, bank transfer, cash) or provider is accounting-only (Manual / Purchase Order) | **No** (accounting record only) |

!!! warning "What a refund does (and does not) do"
    A refund records a negative child `Payment` row, updates invoice payment status and balance due, logs a timeline event, and fires `PaymentRefundedNotification` (emails `payment.refunded`/`invoice.refunded`, webhook `invoice.refunded`). It does **not** restock inventory or cancel shipments/3PL orders—adjust those separately.

**Backoffice flow:** Open **Merchello → Sales → Orders → [Order]**, click **Refund** on a payment, select **Provider** or **Manual Refund**, enter a full or partial amount/percentage (previewed via `PreviewRefundAsync`), supply the required **Reason**, and confirm.

## Provider Refund Support (All 18 Providers)

Disabled providers can still refund existing payments (`requireEnabled: false`).

| Provider | Full / Partial | Mechanism / Notes |
|----------|----------------|-------------------|
| **Stripe**, **PayPal**, **Braintree**, **WorldPay**, **Amazon Pay**, **Mollie**, **Quickpay**, **Revolut** | Yes / Yes | Native gateway Refund APIs |
| **Buckaroo**, **Nets Easy (Nexi)**, **Opayo (Elavon)**, **Kustom**, **Klarna (Direct)** | Yes / Yes | Native gateway Refund APIs |
| **TrueLayer** | Yes / Yes | Closed-loop refund to the paying bank account, funded from your TrueLayer Merchant Account balance |
| **Shop Pay** | Yes / Yes | Shopify Admin GraphQL `refundCreate`; requires `adminAccessToken` (`read_orders`, `write_orders`) |
| **Gift Card** | Yes / Yes | Credits back via `IGiftCardService.RefundToGiftCardAsync` (reactivates unexpired `Depleted` cards) |
| **Manual / Purchase Order** | Yes / Yes | Accounting record only (no gateway call) |
| **Zero-Value (`zero`)** | **No / No** | `$0` order—nothing to refund |

!!! note "Refunds can fail after they are accepted"
    A gateway can accept a refund and report later that it failed. The webhook then marks the refund as failed, adds an internal invoice note with the reason, and makes the amount refundable again so you can reissue it. When Nets Easy splits one refund across several charges and only part of it fails, Merchello adds a note and leaves the amounts for you to check. It does the same when the failed refund cannot be matched to one on the order, which can happen with full WorldPay refunds.

    Most gateways send this without extra setup. Subscribe your webhook to these events where you choose them yourself:

    | Gateway | Event |
    |---------|-------|
    | Stripe | `refund.failed` |
    | PayPal | `PAYMENT.REFUND.FAILED` |
    | Braintree | **Refund: Failed** |
    | WorldPay | `refundFailed` |
    | Revolut | `ORDER_FAILED` |
    | TrueLayer | `refund_failed` |

## Processing, Previewing & Recording Refunds in C#

```csharp
// 1. Preview refundable balance & capabilities (Percentage 0-100 takes precedence over Amount; both null = full remaining)
var preview = await paymentService.PreviewRefundAsync(new PreviewRefundParameters
{
    PaymentId = originalPaymentId, Amount = 25.00m, Percentage = null
}, ct);
// CrudResult<RefundPreviewDto>: PaymentId, ProviderAlias, CurrencyCode, RefundableAmount, RequestedAmount,
// FormattedRefundableAmount, FormattedRequestedAmount, SupportsRefund, SupportsPartialRefund (+ cap fields via API)

// 2. Process provider refund (Amount = null refunds full remaining; 0 fails validation; multiple partials supported)
var result = await paymentService.ProcessRefundAsync(new ProcessRefundParameters
{
    PaymentId = originalPaymentId, Amount = 25.00m,
    Reason = "Customer return", IdempotencyKey = "refund-order-123"
}, ct);

// 3. Record externally processed refund (no gateway call; publishes PaymentRefundedNotification)
var manual = await paymentService.RecordManualRefundAsync(new RecordManualRefundParameters
{
    PaymentId = originalPaymentId, Amount = 50.00m, Reason = "Refunded externally via bank transfer"
}, ct);
```

`ProcessRefundAsync` flow (serialized under the per-invoice lock `InvoicePaymentLocks`): (1) validates payment is not itself a refund and `amount` is within the refundable ceiling (`CalculateRefundableCeilingAsync`: remaining payment balance bounded by invoice net remaining after successful refunds, lost chargebacks `PaymentType.Chargeback`, and prior completed `StoreCredit` RMAs), (2) re-evaluates RBAC refund caps inside the lock when `AuthorizingUser` is supplied, (3) publishes cancelable `PaymentRefundingNotification`, (4) resolves provider (`requireEnabled: false`) and checks `SupportsRefunds`/`SupportsPartialRefunds`, (5) calls `provider.RefundPaymentAsync()`, (6) saves negative child `Payment` (`ParentPaymentId`, `PaymentType.Refund` or `PartialRefund`, `-refundAmount` + `AmountInStoreCurrency`), and (7) publishes `PaymentRefundedNotification`.

!!! warning "Reconciling failed local saves"
    If the gateway refund succeeds but local DB persistence fails, reconcile via `RecordManualRefundAsync` (or `isManualRefund: true`) instead of retrying `ProcessRefundAsync`.

## Backoffice API & RBAC Refund Caps { #backoffice-api-rbac-refund-caps }

Exposed by [`PaymentsApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/PaymentsApiController.cs) (requires `Merchello.Payments.Refund`):

- **Role-based store-currency caps (`MerchelloRefundCap`, `IRefundAuthorizationService`):** See [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md#store-currency-refund-caps).
  - `POST /umbraco/api/v1/payments/{paymentId}/preview-refund` (`{ "amount": 25.00, "percentage": null }`) returns `RefundPreviewDto` including `requestedAmountInStoreCurrency`, `storeCurrencyCode`, `storeCurrencySymbol`, `userMaxRefundAmount`, `enforceRefundCapPerInvoice`, `existingRefundedInStoreCurrency`, `isRefundLimitExceeded`, and `refundLimitExceededReason`.
  - `POST /umbraco/api/v1/payments/{paymentId}/refund` (`{ "amount": 25.00, "reason": "Customer return", "isManualRefund": false }`) rejects any `amount <= 0` with **`400 Bad Request`** (for both provider and manual refunds—omit `amount` or pass `null` to refund the full remaining refundable ceiling). `reason` is required (max 1000 chars).
  - **Pre-check + locked authoritative cap enforcement:** The controller evaluates `IRefundAuthorizationService.AuthorizeRefundAsync` before contacting any gateway and returns **`403 Forbidden`** (`ProblemDetails` with `requestedAmountInStoreCurrency`, `existingRefundedInStoreCurrency`, `maxRefundAmount`, `storeCurrencyCode`, `enforcePerInvoiceCumulative`) if exceeded. `PaymentService` then re-evaluates the cap **inside the per-invoice lock (`InvoicePaymentLocks`)** so concurrent partial refunds cannot race past a cap.
  - **Cumulative cap & refundable ceiling deductions:** When `EnforcePerInvoiceCumulative` is enabled, `existingRefundedInStoreCurrency` cumulatively counts both settled and in-flight/pending non-voided refund rows (`PaymentSuccess || CaptureStatus != PaymentCaptureStatus.Voided`) **and** completed `StoreCredit` RMAs on the invoice. Both the refundable ceiling and null-amount full-remaining refunds deduct prior refunds, lost chargebacks (`PaymentType.Chargeback`), and completed `StoreCredit` RMAs.
  - **Privilege anti-escalation guard (`MerchelloUserGroupPrivilegeGuardHandler`):** Fails closed on `UserGroupSavingNotification`—blocks non-administrators from granting Merchello permissions they do not hold, raising refund caps or adding/switching cap currencies above their own effective cap, or disabling `EnforcePerInvoiceCumulative` when they are cumulatively constrained (and cancels saves whenever the acting backoffice user cannot be resolved on an HTTP request).

## Resulting Payment Status

Derived exclusively by `IPaymentService.CalculatePaymentStatus()`:

| Scenario | Resulting Status |
|----------|------------------|
| Full refund (`NetPayment <= 0`) or partials totaling full paid | `Refunded` |
| Partial refund (`TotalRefunded > 0` and `0 < NetPayment < TotalPaid`) | `PartiallyRefunded` |
| Refund on partially paid invoice | `PartiallyRefunded` if `NetPayment > 0`, else `Refunded` |

Refund methods return `CrudResult<Payment>`; inspect `result.Messages` where `ResultMessageType == ResultMessageType.Error` on failure.

## Next Steps

- [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md) · [Payment System Overview](payment-system-overview.md) · [Built-in Payment Providers](payment-providers.md) · [Orders Overview](../orders/orders-overview.md) · [Inventory & Stock](../products/inventory-and-stock.md)
