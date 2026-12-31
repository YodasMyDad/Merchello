---
description: End-to-end Returns, Exchanges, and Item-Level Refunds (RMA) in Merchello across Backoffice, Customer Account Portal, Store Policies, inventory restocking, store credit, reporting, emails, webhooks, Automate, and Umbraco.AI.
---

# Returns, Exchanges & Item-Level Refunds (RMA)

Merchello provides a complete Return Merchandise Authorization (RMA) engine supporting both **staff-initiated returns** in the Umbraco Backoffice and **customer self-service returns** in `<merchello-account-portal>`.

<figure class="merch-shot" markdown>
  <div class="merch-shot__chrome"><span class="merch-shot__dots"><span></span><span></span><span></span></span><span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-returns</span><span class="merch-shot__zoom-hint">Click to zoom</span></div>

  ![Backoffice Returns and RMA Workspace](../assets/screenshots/backoffice-returns.png)

  <figcaption><strong>Backoffice Returns &amp; RMA</strong> — Track pending reviews, in-transit parcels, awaiting-settlement totals, status filters, and staff-initiated returns under <strong>Sales &rarr; Returns</strong>.</figcaption>
</figure>

## Lifecycle Overview

Every return tracks line-item quantities (`Requested`, `Received`, `Restocked`), inspection condition, restocking eligibility, multi-currency refund math, optimistic concurrency (`ConcurrencyStamp`), and full audit timestamps (`DateRequested`, `DateApproved`, `DateRejected`, `DateInTransit`, `DateReceived`, `DateCompleted`, `DateCancelled`). `ReturnStatus` defines nine enum values: `Requested` (`10`), `Pending` (`20`), `Approved` (`30`), `Rejected` (`40`), `InTransit` (`50`), `Received` (`60`), `Processing` (`70`), `Completed` (`80`), and `Cancelled` (`90`) — with `Pending` available for an intermediate review step, and `Processing` for a return whose refund has started but is not finished:

```mermaid
flowchart LR
  Requested --> Approved
  Requested --> Rejected
  Approved --> InTransit["In Transit"]
  Approved --> Received
  InTransit --> Received
  Received --> Completed["Completed (Settled)"]
  Received --> Processing["Processing (refund not finished)"]
  Processing --> Completed
  Requested --> Cancelled
  Approved --> Cancelled
  InTransit --> Cancelled
  Received --> Cancelled
```

A return in `Processing` can only be cancelled when none of its money went back: see [Cancelling a Return After a Refund](#cancelling-a-return-after-a-refund).

## Store-Level Returns & RMA Policy

Configure return policy defaults (and manage Return Reasons) per store under **Merchello → Configuration → Store Settings → Returns & Reviews → Returns & RMA** (policy settings persist in `MerchelloStore.Returns` when you click **Save**, while Return Reasons auto-save immediately; both are included in Config Sync snapshots):

- **Customer Self-Service Returns (`EnableCustomerSelfServiceReturns`):** Enable or disable customer-initiated returns from `<merchello-account-portal>`.
- **Return Window (`ReturnWindowDays`):** Maximum number of days after order shipment/delivery during which customers can request a return (`0` = no time limit).
- **Require Order Shipped (`RequireShippedForSelfService`):** Block customer self-service returns until the order has been shipped or completed. Staff can still initiate returns on paid unshipped orders when needed, while automatic warehouse restocking is automatically blocked for unshipped orders whose inventory was never deducted.
- **Allowed Self-Service Resolutions (`AllowRefundResolution`, `AllowStoreCreditResolution`, `AllowExchangeResolution`):** Choose which resolution types (`Refund`, `Store Credit`, `Exchange`) customers may select in the Account Portal.
- **Default Restocking Fee (`DefaultRestockingFeePercentage`):** Optional percentage (`0–100`) pre-filled during Backoffice settlement.
- **Auto-Restock Resellable Items by Default (`AutoRestockResellableByDefault`):** Default toggle state in the **Receive & Inspect** modal.
- **Return Shipping Address Override (`ReturnAddressOverride`):** Optional warehouse/returns address printed in `ReturnApproved` emails (falls back to the main Store Address when blank).

## Eligibility & Refund Math Guardrails

- **Paid Order Gate:** Only invoices with captured payments (`TotalPaid > 0`) are eligible for RMA creation.
- **Exact Penny-Parity Tax & Discount Math:** Computes post-discount line-item refund amounts honoring tax-exclusive (Net), tax-inclusive (`PricesIncludeTax` / Gross), B2B `Customer.TaxExempt`, non-tax-reducing order discounts, and exact final-unit remainder allocation (for example, returning 3 units of a $20.00 order refunds `$6.67 + $6.67 + $6.66 = $20.00` with zero penny drift).
- **Invoice Settlement Ceiling & Dispute Gate:** Bounds remaining refundable/settleable value to **`NetPayment` (`TotalPaid - TotalRefunded - TotalChargedBack`) minus prior completed `StoreCredit` returns**, and hard-blocks RMA creation and settlement whenever an invoice has an active dispute (`HasActiveDispute`) or lost chargeback (`ChargedBack` / `TotalChargedBack > 0`).
- **Lock Ordering & Settlement Lease:** Serializes concurrent RMA creation, receipt, restocking, and settlement using canonical lock ordering (**`ReturnLock → InvoicePaymentLocks`**) and claims settlement atomically via a 5-minute `settle:` `ConcurrencyStamp` lease with crash recovery so concurrent or retried settlements can never double-refund or double-credit.

## Resolution Types

When creating or settling an RMA, staff can settle via three resolution modes:

1. **Refund to Original Payment (`ReturnType.Refund`):**
   - Deducts any optional **Restocking Fee** and validates against remaining refundable payment balance via `IPaymentService.PreviewRefundAsync`.
   - Enforces Backoffice RBAC (`Merchello.Payments.Refund`) and cumulative per-group store-currency refund caps (`IRefundAuthorizationService.AuthorizeInvoiceSettlementAsync`) with deterministic idempotency keys (`return-refund-{returnId:N}`, then `return-refund-{returnId:N}-2` and so on) preventing double refunds.
   - Covers every payment of the order in one action: see [Orders Paid With More Than One Payment](#orders-paid-with-more-than-one-payment).
2. **Store Credit (`ReturnType.StoreCredit`):**
   - Issues a new reloadable `GiftCardType.StoreCredit` gift card or reloads an existing active, non-expired card belonging to the same customer via `IGiftCardService` (linked via `Return.GiftCardId` and `GiftCardTransaction.ReturnId` with database-level idempotency).
   - Enforces the same `IRefundAuthorizationService` cumulative cap even on invoices without a card payment.
3. **Exchange (`ReturnType.Exchange`):**
   - Defaults to a **$0 even exchange** with an optional searchable replacement order picker (`Return.ExchangeInvoiceId`), or allows opting into a monetary difference refund when exchanging for a lower-priced item (subject to refund caps).

### Orders Paid With More Than One Payment

One refund action covers the whole amount, however the order was paid (for example a gift card and a card). Unless staff choose one payment, Merchello divides the refund:

1. The payment with the **most left to refund** is used first, then the next, until the amount is reached. When two payments have the same amount left, the oldest is used first. This gives as few refunds as possible.
2. A payment whose provider does not support partial refunds is only used when it can be refunded in full.
3. A payment that no gateway can refund (such as a purchase order, or a gateway that was removed) has to be paid back by hand: see [A Part That Staff Pay Back by Hand](#a-part-that-staff-pay-back-by-hand).
4. If the payments cannot cover the amount, nothing is refunded and staff see why.

Each payment gets its own refund record and its own idempotency key. Refund limits count the whole amount in store currency, not each part, and a foreign-currency invoice uses the exchange rate that was locked on it. `Return.RefundPaymentId` points at the largest refund, and `ReturnDetailDto.Refunds` lists them all. The customer gets one refund email, when the whole refund is done.

### A Part That Staff Pay Back by Hand

Before anything is sent, the **Settle / Refund** window shows which part the gateway refunds by itself and which part staff have to pay back themselves. Staff tick **I have paid back ... by hand** for that part.

- **Confirmed:** the gateway part is refunded, the manual part is recorded, and the return is `Completed`.
- **Not confirmed:** the gateway part is refunded and the return stays in `Processing`. It shows the manual part as **To pay by hand**. Pay it, open **Settle / Refund** again and confirm it to complete the return. A manual refund of the same amount that is recorded on the order page counts as well.

Staff who paid the whole amount back themselves tick **Record as manual / offline refund** instead. Nothing is sent to a gateway then.

**API clients:** `POST /returns/{id}/refund/preview` takes the same body as `POST /returns/{id}/refund` and returns `automaticAmount`, `manualAmount` and the `parts`, without sending or saving anything. Send `manualAmountPaid` with the refund to confirm the manual part; it must be equal to `manualAmount`, otherwise nothing is refunded and the answer is `400`. Without it, the answer is `200` with the return in `Processing`, a text in `warnings` that names the open part, and the amount in `manualAmountDue`. `isManualRefund: true` confirms the whole refund.

### When a Refund Does Not Finish

If the refund of one payment fails, the others are still made and kept. The return stays in `Processing` and shows what was refunded, what is left, and which refunds are **Not confirmed**.

A refund is **Not confirmed** when the gateway gave no answer that proves what happened, such as a timeout or a general error. Merchello counts it as refunded until someone has checked. Look the payment up at the gateway, open **Settle / Refund** again, and choose for that refund:

| Choice | What Merchello does |
| --- | --- |
| Not sure: send the same refund again | Sends the same amount with the same idempotency key. Only offered within 55 minutes of the first attempt, and for gateways that document that they do not pay the same key twice: Amazon Pay, Klarna, Kustom, Mollie, PayPal, Shop Pay, Stripe, TrueLayer and gift cards. |
| It was refunded: only record it | Records the refund without calling the gateway. |
| It was not refunded: make a new refund | Marks it as failed and sends a new refund with a new key. Someone with a refund limit cannot choose this for a refund that they started themselves: someone else who may refund payments has to. The same applies to cancelling the return with this answer. |

For all other gateways (Braintree, Buckaroo, Nets Easy, Opayo, Quickpay, Revolut, WorldPay and custom providers that do not set `SupportsRefundIdempotency`) one of the last two answers is required, because a repeated request could be paid twice. The server enforces this for API clients too.

An unconfirmed refund that version 2.14.2 or older left behind is linked only to a refund that the gateway itself reported, never to one that staff made on the order page. When nothing is left to refund on the order, you can cancel such a return without an answer.

A repeat is always the same request as the first one, with the reason that was entered then. Once the customer's personal data is erased that reason is gone, so the refund cannot be sent again and needs one of the last two answers.

**An answer counts only for the refund it is about.** If a colleague has answered already, or the gateway has reported the refund in the meantime, the answer is refused, nothing is refunded, and staff are asked to reload the return. API clients send the refund's `number` in `unconfirmedRefunds` and get a `400` in that case.

**Refunds from before an update:** older versions saved nothing about a refund that did not finish. A return that such a version left in `Processing` is never sent again by itself: look at the gateway first. For **only record it**, set the refund amount to what the gateway shows. If more than one payment can have been refunded, also choose the payment.

Processing the refund again sends only what is missing. If the gateway's webhook reports the refund in the meantime, Merchello links it and does not send it again. One reported refund settles one return: when two returns wait for the same amount on the same payment, the other one stays **Not confirmed**. To stop at the amount that was already refunded, enter that amount as the override amount.

### Cancelling a Return After a Refund

- A return cannot be cancelled once any of its refund, or its store credit, was made. Finish the refund instead.
- A return with a refund that is **Not confirmed** can only be cancelled when staff confirm that they checked the gateway and the refund was not made. API clients send the numbers of those refunds in `refundsNotMade`. If the return has other unconfirmed refunds by then, it is not cancelled. This answer needs the **Payments.Refund** permission and a signed-in user, and it follows the same limit rule as above.
- A refund made from the order page, or straight at the gateway, does not belong to the return. It does not block cancelling, but the return shows the amount and staff get a warning.

## Inspection & Warehouse Restocking

During **Receive & Inspect**, warehouse staff grade each returned line item (`New`, `Like New`, `Used`, `Damaged`, or `Defective`):

- **Resellable conditions (`New`, `Like New`, `Used`):** Can be automatically restocked on receipt or manually restocked later via the **Restock Items** modal, which lets staff specify partial quantities and override the destination warehouse per line item. It follows the same rules as `IInventoryService.ReverseAllocationAsync` (recording `InventoryMovement` entries and respecting bundle components).
- **All or nothing:** The restocked count and the stock are saved in one transaction, so an error, a cancelled request or two people at once can neither lose stock nor add it twice.
- **Deleted products:** An item whose product is no longer kept in the warehouse is skipped with a warning. The other items are restocked, and the return can still be received and refunded.
- **Non-restockable conditions (`Damaged`, `Defective`):** Automatically blocked from warehouse restocking so defective stock never re-enters sellable inventory.
- **Unshipped Orders & Cancellation Guard:** Restocking is disabled for line items whose original order was never shipped, and returns cannot be cancelled once any items have been restocked.

## Return Reasons Configuration

Seven standard return reasons are seeded automatically per store on startup (`EnsureDefaultReturnReasonsHandler`), including `"Other"` with **Comment Required** enabled. Manage reasons alongside the return policy under **Merchello → Configuration → Store Settings → Returns & Reviews → Returns & RMA** (changes to Return Reasons auto-save immediately, whereas the policy fields above use the workspace **Save** button):

- **Per-Store Isolation & Cloning:** Return reasons are scoped per store (`ReturnReason.StoreId`), cloned when creating stores from an existing template, and included in Config Sync snapshots.
- **Drag-and-Drop Ordering:** Reorder reasons via drag-and-drop handles or keyboard **Move up / Move down** buttons (`PUT /return-reasons/reorder`), toggle Active inline, and add/edit reasons in a dedicated sidebar modal.
- **Audit Preservation:** Reasons referenced by historical returns cannot be hard-deleted; deactivate them to hide them from new requests while preserving historical RMAs.

## Backoffice Workflows

- **Returns Workspace (`Merchello → Sales → Orders → Returns`):**
  - Clickable KPI summary bar (`Pending Review`, `In Transit`, `Awaiting Settlement`, `Total Settled`) powered by `GET /returns/stats`.
  - Filter by status tabs (`All`, `Requested`, `Approved`, `In Transit`, `Received`, `Completed`, `Rejected`, `Cancelled`) with live counts, resolution type filter, sortable columns (`RMA`, `Status`, `Requested`), search across RMA/invoice/tracking/customer, URL query-parameter sync, and a direct **Create Return** button with built-in searchable order picker.
- **Order Detail Integration:** Every order detail page includes a **Returns (RMA)** panel listing linked RMAs and a **Create Return / Item Refund** action opening the item-level eligibility modal.
- **Return Detail Workspace:** Manage the full lifecycle (`Approve`, `Reject`, `Mark In Transit`, `Receive & Inspect`, `Restock Items`, `Settle / Refund`, `Cancel Return`), see every refund the return sent and what is still open, edit internal **Staff Notes** inline (`PUT /returns/{id}/notes`), navigate directly to linked Customer, Order, Store Credit, and Exchange Order records, and inspect every timestamped milestone in the Return Timeline.

## Customer Self-Service (`<merchello-account-portal>`)

Signed-in members can manage returns directly from the **Returns** tab and individual non-cancelled order details in the Account Portal widget:

- Check return eligibility (`GET /api/merchello/account/orders/{invoiceId}/return-eligibility`) returning customer-safe `CustomerReturnEligibilityDto` (omitting internal warehouse/payment ceiling fields) with store policy window and allowed resolution types.
- View a live estimated refund summary and submit return requests (`POST /api/merchello/account/orders/{invoiceId}/returns`).
- Submit or update return shipment carrier & tracking details (`POST /api/merchello/account/returns/{id}/tracking`).
- Cancel open requests prior to warehouse receipt with an optional cancellation reason (`POST /api/merchello/account/returns/{id}/cancel`), and view both rejection and cancellation reasons on return cards.
- All storefront return routes enforce authenticated member sessions (`401`), CSRF protection (`403`), rate limiting (`429`), strict `CustomerId` IDOR ownership checks (`404`), SQL-level pagination, and omit internal `StaffNotes`.

## Reporting, GDPR/DSAR, Notifications, Emails, Webhooks, Automate & AI

- **Financial Reporting (`ReportingService`):** Sales summaries include completed Store Credit returns in `Returns` and retained `RestockingFee` amounts in `ReturnFees`, keeping `TotalSales` reconciled to exact cash retained.
- **GDPR / DSAR (`CustomerPrivacyService`):** DSAR exports include customer returns with full `LineItems` and `DateInTransitUtc`, and customer erasure anonymizes return records cleanly.
- **12 Domain Notifications (`Merchello.Core.Notifications.Return`):** Cancelable pre-event (`ReturnRequesting`, `ReturnApproving`, `ReturnRejecting`, `ReturnReceiving`, `ReturnRefunding`, `ReturnStatusChanging` — including on auto-approval) and post-commit (`ReturnRequested`, `ReturnApproved`, `ReturnRejected`, `ReturnReceived`, `ReturnRefunded`, `ReturnStatusChanged`).
- **5 Built-In MJML Email Templates & 6 Topics:** `ReturnRequested.cshtml`, `ReturnApproved.cshtml` (with `ReturnAddressOverride` fallback and item breakdown), `ReturnRejected.cshtml`, `ReturnReceived.cshtml`, `ReturnRefunded.cshtml` (`return.requested`, `return.approved`, `return.rejected`, `return.received`, `return.refunded`, `return.status_changed`). Auto-approved returns suppress duplicate `return.requested` emails, and RMA cash refunds suppress duplicate generic payment-refunded emails when `return.refunded` is active.
- **6 Outbound Webhook Topics:** `return.requested`, `return.approved`, `return.rejected`, `return.received`, `return.refunded`, `return.status_changed`.
- **Umbraco Automate (`Merchello.Automate`):** 4 store-aware triggers (`merchello.returnRequested`, `merchello.returnApproved`, `merchello.returnReceived`, `merchello.returnRefunded`).
- **Umbraco.AI (`Merchello.AI`):** `merchello_get_return` & `merchello_search_returns` read-only RBAC tools (masking customer PII when the caller lacks `Merchello.Customers.Read`) plus `MerchelloReturnEntityAdapter` for live RMA workspace context.
