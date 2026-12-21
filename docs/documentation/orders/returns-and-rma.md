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

Every return tracks line-item quantities (`Requested`, `Received`, `Restocked`), inspection condition, restocking eligibility, multi-currency refund math, optimistic concurrency (`ConcurrencyStamp`), and full audit timestamps (`DateRequested`, `DateApproved`, `DateRejected`, `DateInTransit`, `DateReceived`, `DateCompleted`, `DateCancelled`). `ReturnStatus` defines nine enum values: `Requested` (`10`), `Pending` (`20`), `Approved` (`30`), `Rejected` (`40`), `InTransit` (`50`), `Received` (`60`), `Processing` (`70`), `Completed` (`80`), and `Cancelled` (`90`) — with `Pending` and `Processing` available for intermediate review/settlement workflows alongside the standard lifecycle below:

```mermaid
flowchart LR
  Requested --> Approved
  Requested --> Rejected
  Approved --> InTransit["In Transit"]
  Approved --> Received
  InTransit --> Received
  Received --> Completed["Completed (Settled)"]
  Requested --> Cancelled
  Approved --> Cancelled
  InTransit --> Cancelled
```

## Store-Level Returns & RMA Policy

Configure return policy defaults (and manage Return Reasons) per store under **Merchello → Configuration & Developer → Store Settings → Returns & Reviews → Returns & RMA** (policy settings persist in `MerchelloStore.Returns` when you click **Save**, while Return Reasons auto-save immediately; both are included in Config Sync snapshots):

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
   - Enforces Backoffice RBAC (`Merchello.Payments.Refund`) and cumulative per-group store-currency refund caps (`IRefundAuthorizationService.AuthorizeInvoiceSettlementAsync`) with deterministic idempotency keys (`return-refund-{returnId:N}`) preventing double refunds.
2. **Store Credit (`ReturnType.StoreCredit`):**
   - Issues a new reloadable `GiftCardType.StoreCredit` gift card or reloads an existing active, non-expired card belonging to the same customer via `IGiftCardService` (linked via `Return.GiftCardId` and `GiftCardTransaction.ReturnId` with database-level idempotency).
   - Enforces the same `IRefundAuthorizationService` cumulative cap even on invoices without a card payment.
3. **Exchange (`ReturnType.Exchange`):**
   - Defaults to a **$0 even exchange** with an optional searchable replacement order picker (`Return.ExchangeInvoiceId`), or allows opting into a monetary difference refund when exchanging for a lower-priced item (subject to refund caps).

## Inspection & Warehouse Restocking

During **Receive & Inspect**, warehouse staff grade each returned line item (`New`, `Like New`, `Used`, `Damaged`, or `Defective`):

- **Resellable conditions (`New`, `Like New`, `Used`):** Can be automatically restocked on receipt or manually restocked later via the **Restock Items** modal, which lets staff specify partial quantities and override the destination warehouse per line item via `IInventoryService.ReverseAllocationAsync` (recording `InventoryMovement` entries and respecting bundle components).
- **Non-restockable conditions (`Damaged`, `Defective`):** Automatically blocked from warehouse restocking so defective stock never re-enters sellable inventory.
- **Unshipped Orders & Cancellation Guard:** Restocking is disabled for line items whose original order was never shipped, and returns cannot be cancelled once any items have been restocked.

## Return Reasons Configuration

Seven standard return reasons are seeded automatically per store on startup (`EnsureDefaultReturnReasonsHandler`), including `"Other"` with **Comment Required** enabled. Manage reasons alongside the return policy under **Merchello → Configuration & Developer → Store Settings → Returns & Reviews → Returns & RMA** (changes to Return Reasons auto-save immediately, whereas the policy fields above use the workspace **Save** button):

- **Per-Store Isolation & Cloning:** Return reasons are scoped per store (`ReturnReason.StoreId`), cloned when creating stores from an existing template, and included in Config Sync snapshots.
- **Drag-and-Drop Ordering:** Reorder reasons via drag-and-drop handles or keyboard **Move up / Move down** buttons (`PUT /return-reasons/reorder`), toggle Active inline, and add/edit reasons in a dedicated sidebar modal.
- **Audit Preservation:** Reasons referenced by historical returns cannot be hard-deleted; deactivate them to hide them from new requests while preserving historical RMAs.

## Backoffice Workflows

- **Returns Workspace (`Merchello → Sales → Returns`):**
  - Clickable KPI summary bar (`Pending Review`, `In Transit`, `Awaiting Settlement`, `Total Settled`) powered by `GET /returns/stats`.
  - Filter by status tabs (`All`, `Requested`, `Approved`, `In Transit`, `Received`, `Completed`, `Rejected`, `Cancelled`) with live counts, resolution type filter, sortable columns (`RMA`, `Status`, `Requested`), search across RMA/invoice/tracking/customer, URL query-parameter sync, and a direct **Create Return** button with built-in searchable order picker.
- **Order Detail Integration:** Every order detail page includes a **Returns (RMA)** panel listing linked RMAs and a **Create Return / Item Refund** action opening the item-level eligibility modal.
- **Return Detail Workspace:** Manage the full lifecycle (`Approve`, `Reject`, `Mark In Transit`, `Receive & Inspect`, `Restock Items`, `Settle / Refund`, `Cancel Return`), edit internal **Staff Notes** inline (`PUT /returns/{id}/notes`), navigate directly to linked Customer, Order, Store Credit, and Exchange Order records, and inspect every timestamped milestone in the Return Timeline.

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
