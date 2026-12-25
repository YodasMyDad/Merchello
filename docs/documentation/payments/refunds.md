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

**Is the refunded money due again?** That is decided when the refund is made. If the order asked for nothing at that moment, the customer does not owe the refund, and a later change of the order asks only for what was added. If the order still had a balance due, the refund is added to it. Refunds from before this rule count as not owed when the payments together cover the total, until the order is changed or refunded again.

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
    A gateway can accept a refund and report later that it failed. The webhook then marks the refund as failed, adds an internal invoice note with the reason, and makes the amount refundable again so you can reissue it. When Nets Easy splits one refund across several charges and only part of it fails, only that part becomes refundable again.

    Merchello matches the failure by the gateway's refund ID. When it cannot tell which refund failed, or the gateway reports an unclear end, the refund still counts as made. An internal note asks you to check the gateway, and the **Refund** window asks for the answer, as described below. A failure that matches no refund on the order only adds a note.

    If the gateway later reports the failed refund as made after all, it counts as refunded again and a note says so. When the gateway reports a refund as made and more than one refund of the order can be meant, Merchello does not guess: everything keeps counting, and a note asks you to check the gateway.

    - **Messages:** emails and webhooks that announced the refund are not corrected. The internal note tells your staff, who can contact the customer. A refund that counts again is announced again.

    - **Gift cards:** a card that waited because of the refund is issued. A card that was taken back or suspended stays that way, because you normally refund again. A note says which cards those are. If you do not refund again, activate a suspended card under **Gift Cards**.
    - **Tax:** your tax provider still has the tax return of the failed refund. The next refund of the order uses it, so the tax is not returned twice. If you do not refund again, correct the return at the tax provider. A note says so.

    Mollie, Amazon Pay, Nets Easy, Buckaroo and Quickpay send this without extra setup. Subscribe your webhook to these events where you choose them yourself:

    | Gateway | Event |
    |---------|-------|
    | Stripe | `refund.failed` |
    | PayPal | `PAYMENT.REFUND.FAILED` |
    | Braintree | **Refund: Failed** |
    | WorldPay | `refundFailed` |
    | Revolut | `ORDER_FAILED` |
    | TrueLayer | `refund_failed`, and `payment_reversed` for a payment that TrueLayer sent back |

!!! warning "Refunds without a clear answer"
    When a gateway does not say whether it made a refund, for example after a timeout, Merchello counts it as made. No other refund of that order can be started until someone has checked the gateway and recorded the answer. The **Refund** window lists these refunds and asks for each one what the gateway shows:

    | Answer | What Merchello does |
    |--------|---------------------|
    | It was refunded: only record it | Records the refund without calling the gateway |
    | It was not refunded: make a new refund | Removes it, so that you can refund again |
    | Not sure: send the same refund again | Sends the same request with the same key. Only offered within 55 minutes of the first try, and for gateways that document that they do not pay the same key twice: Amazon Pay, Klarna, Kustom, Mollie, PayPal, Shop Pay, Stripe and TrueLayer |

    **Who can answer:** someone with a refund limit cannot state that a refund they started themselves was not made. Someone else who may refund payments has to do that, and the window says so. The amount keeps counting towards the limit of the person who started it, unless the gateway itself reported the failure. People without a limit can always answer.

    A webhook that reports the refund, or its failure, gives the answer by itself. The refund of a return is answered [on that return](../orders/returns-and-rma.md#when-a-refund-does-not-finish). This applies to every refund: from the order page, the API, Umbraco Automate and AI proposals.

!!! note "Stores that change their gateway account"
    A payment is refunded, captured and voided with the gateway account that took it, also after the store switched between its own account and the global one. Payments taken with version 2.14.2 or older use the account that the store uses now. When the store's own credentials were removed, Merchello can only try the global account, and the error says so.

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
    If the gateway makes the refund but it cannot be saved, `ProcessRefundAsync` returns an error with `IsOutcomeUnknown`, and the refund keeps counting as made. Record it as refunded in the refund window, or with `RecordManualRefundAsync` (or `isManualRefund: true`). Do not send it again.

An idempotency key belongs to one refund. `ProcessRefundAsync` returns an error, and sends nothing, when the key belongs to:

- a refund that the gateway refused, that failed later, or that staff marked as not made
- a refund of another amount or another payment

Use a new key for the new refund. The refund window does this by itself.

When `result` is a `PaymentRefundResult` with `IsOutcomeUnknown = true`, the money may have gone back. Do not start another refund: `IUnconfirmedRefundService.ResolveAsync` records what the gateway shows.

## Backoffice API & RBAC Refund Caps { #backoffice-api-rbac-refund-caps }

Exposed by [`PaymentsApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/PaymentsApiController.cs) (requires `Merchello.Payments.Refund`):

- **Role-based store-currency caps (`MerchelloRefundCap`, `IRefundAuthorizationService`):** See [Permissions & Roles (RBAC)](../store-configuration/permissions-and-rbac.md#store-currency-refund-caps).
  - `POST /umbraco/api/v1/payments/{paymentId}/preview-refund` (`{ "amount": 25.00, "percentage": null }`) returns `RefundPreviewDto` including `requestedAmountInStoreCurrency`, `storeCurrencyCode`, `storeCurrencySymbol`, `userMaxRefundAmount`, `enforceRefundCapPerInvoice`, `existingRefundedInStoreCurrency`, `isRefundLimitExceeded`, and `refundLimitExceededReason`.
  - `POST /umbraco/api/v1/payments/{paymentId}/refund` (`{ "amount": 25.00, "reason": "Customer return", "isManualRefund": false }`) rejects any `amount <= 0` with **`400 Bad Request`** (for both provider and manual refunds—omit `amount` or pass `null` to refund the full remaining refundable ceiling). `reason` is required (max 1000 chars).
  - `RefundPreviewDto.unconfirmedRefunds` lists the refunds without a clear answer. `POST /umbraco/api/v1/payments/{paymentId}/unconfirmed-refunds/{refundId}/resolve` (`{ "action": 10 }`; `0` send again, `10` record as refunded, `20` not refunded) records the answer. `notRefundedNeedsColleague` is `true` when the current user cannot answer `20`. In the payment list of an invoice, `hasUnconfirmedRefund` marks the payments that have such a refund.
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
