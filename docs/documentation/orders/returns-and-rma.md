---
description: End-to-end Returns, Exchanges, and Item-Level Refunds (RMA) in Merchello across Backoffice, Customer Account Portal, inventory restocking, store credit, emails, webhooks, Automate, and Umbraco.AI.
---

# Returns, Exchanges & Item-Level Refunds (RMA)

Merchello provides a complete Return Merchandise Authorization (RMA) engine supporting both **staff-initiated returns** in the Umbraco Backoffice and **customer self-service returns** in `<merchello-account-portal>`.

## Lifecycle Overview

Every return tracks line-item quantities (`Requested`, `Received`, `Restocked`), inspection condition, restocking eligibility, multi-currency refund math, and full audit timestamps:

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
```

## Resolution Types

When creating or settling an RMA, staff can settle via three resolution modes:

1. **Refund to Original Payment (`ReturnType.Refund`):**
   - Computes exact post-discount line-item refund amounts honoring both tax-exclusive (Net) and tax-inclusive (`PricesIncludeTax` / Gross) pricing, plus locked invoice exchange rates (`PricingExchangeRate`) for `*InStoreCurrency` reporting.
   - Deducts any optional **Restocking Fee** and validates against remaining refundable payment balance via `IPaymentService.PreviewRefundAsync`.
   - Enforces Backoffice RBAC (`Merchello.Payments.Refund`) and per-group store-currency refund caps (`IRefundAuthorizationService`) with deterministic idempotency keys (`return-refund-{returnId:N}`) preventing double refunds.
2. **Store Credit (`ReturnType.StoreCredit`):**
   - Issues a reloadable `GiftCardType.StoreCredit` gift card (or reloads an existing specified card) via `IGiftCardService`, linked directly to the customer and RMA (`Return.GiftCardId` and `GiftCardTransaction.ReturnId`).
3. **Exchange (`ReturnType.Exchange`):**
   - Completes an even-value swap ($0 refund) or optional difference refund, with optional link to a replacement order (`Return.ExchangeInvoiceId`).

## Inspection & Warehouse Restocking

During **Receive & Inspect**, warehouse staff grade each returned line item (`New`, `Like New`, `Used`, `Damaged`, or `Defective`):

- **Resellable conditions (`New`, `Like New`, `Used`):** Can be automatically or manually restocked into warehouse inventory via `IInventoryService.ReverseAllocationAsync` (recording `InventoryMovement` entries and respecting bundle components).
- **Non-restockable conditions (`Damaged`, `Defective`):** Automatically blocked from warehouse restocking so defective stock never re-enters sellable inventory.

## Return Reasons Configuration

Seven standard return reasons are seeded automatically on startup (`EnsureDefaultReturnReasonsHandler`), including `"Other"` with **Comment Required** enabled. Manage reasons per store under **Merchello > Store Settings > Return Reasons**:

- Add, edit, reorder, or deactivate reasons.
- Toggle **Require customer comment** to enforce explanation notes on specific reasons.
- Reasons referenced by historical returns cannot be hard-deleted; deactivate them to hide them from new requests while preserving audit history.

## Backoffice Workflows

- **Returns Workspace (`Merchello > Returns`):** Filter RMAs by status tab (`All`, `Requested`, `Approved`, `In Transit`, `Received`, `Completed`, `Rejected`), resolution type, or search by RMA number, invoice number, tracking number, or customer.
- **Order Detail Integration:** Every order detail page includes a **Returns (RMA)** panel listing linked RMAs and a **Create Return / Item Refund** action opening the item-level eligibility modal.
- **Return Detail Workspace:** Manage the full lifecycle (`Approve`, `Reject`, `Mark In Transit`, `Receive & Inspect`, `Restock Items`, `Settle / Refund`, `Cancel Return`), view financial summaries in presentment and store currency, and track every milestone in the Return Timeline.

## Customer Self-Service (`<merchello-account-portal>`)

Signed-in members can manage returns directly from the **Returns** tab and individual order details in the Account Portal widget:

- Check return eligibility (`GET /api/merchello/account/orders/{invoiceId}/return-eligibility`) and request returns (`POST /api/merchello/account/orders/{invoiceId}/returns`).
- Submit return shipment carrier & tracking details (`POST /api/merchello/account/returns/{id}/tracking`).
- Cancel open requests prior to warehouse receipt (`POST /api/merchello/account/returns/{id}/cancel`).
- All storefront return routes enforce authenticated member sessions (`401`), CSRF protection (`403`), rate limiting (`429`), strict `CustomerId` IDOR ownership checks (`404`), and omit internal `StaffNotes`.

## Notifications, Emails, Webhooks, Automate & AI

- **12 Domain Notifications (`Merchello.Core.Notifications.Return`):** Cancelable pre-event (`ReturnRequesting`, `ReturnApproving`, `ReturnRejecting`, `ReturnReceiving`, `ReturnRefunding`, `ReturnStatusChanging`) and post-commit (`ReturnRequested`, `ReturnApproved`, `ReturnRejected`, `ReturnReceived`, `ReturnRefunded`, `ReturnStatusChanged`).
- **5 Built-In MJML Email Templates & 6 Topics:** `ReturnRequested.cshtml`, `ReturnApproved.cshtml`, `ReturnRejected.cshtml`, `ReturnReceived.cshtml`, `ReturnRefunded.cshtml` (`return.requested`, `return.approved`, `return.rejected`, `return.received`, `return.refunded`, `return.status_changed`), included in Email Starter Presets.
- **6 Outbound Webhook Topics:** `return.requested`, `return.approved`, `return.rejected`, `return.received`, `return.refunded`, `return.status_changed`.
- **Umbraco Automate (`Merchello.Automate`):** 4 store-aware triggers (`merchello-return-requested`, `merchello-return-approved`, `merchello-return-received`, `merchello-return-refunded`).
- **Umbraco.AI (`Merchello.AI`):** `merchello_get_return` & `merchello_search_returns` read-only RBAC tools plus `MerchelloReturnEntityAdapter` for live RMA workspace context.
