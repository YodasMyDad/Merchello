---
title: Draft Orders & B2B Quotes
description: Build staff-created quotes and B2B draft orders with custom line items, negotiated discounts, tax-exempt toggles, Quote PDFs, timed inventory holds, hosted payment links, and one-click conversion to live invoices.
---

# Draft Orders & B2B Quotes

<p class="merch-lead">
  Create phone orders, wholesale quotes, and B2B purchase drafts without polluting your live financial ledger—then download a branded Quote PDF, email a timed hosted payment link (<code>/checkout/draft/{token}</code>), or convert directly to a live <code>Invoice</code>.
</p>

## Draft Orders vs. Manual Orders — When to Use Which

| Need | Use **Draft Orders (`Merchello → Sales → Orders → Draft Orders`)** | Use **[Manual Orders](manual-orders.md) (`Merchello → Sales → Orders → Create order`)** |
| --- | --- | --- |
| **Customer approval / quote stage** | **Yes** — stays off revenue reports until approved or paid | No — creates a live `Invoice` immediately |
| **Branded Quote PDF** | **Yes** (`Download Quote PDF` / `RenderQuotePdfAsync`) | Invoice PDF only |
| **Self-service checkout link** | **Yes** — hosted `/checkout/draft/{token}` with expiry | Standard Payment Link on an existing invoice |
| **Temporary stock reservation** | **Yes** — optional timed hold (`15 min` – `30 days`) auto-released on expiry | Reserves immediately upon invoice creation |
| **Immediate Net-30 B2B invoice** | Create quote → **Convert to Unpaid Invoice** | **Fastest** — creates unpaid invoice directly |

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-draft-orders</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Draft Orders and B2B Quotes Workspace](../assets/screenshots/backoffice-draft-orders.png){ loading=lazy }

<figcaption><strong>Draft Orders &amp; B2B Quotes:</strong> Manage open quotes, PO numbers, tax-exempt overrides, timed payment links, Quote PDF downloads, and 1-click invoice conversion.</figcaption>
</figure>

## Lifecycle (`DraftOrderStatus`)

```mermaid
flowchart LR
    Open["Open (0)<br/>Optional Timed Stock Hold"] --> LinkSent["LinkSent (10)<br/>/checkout/draft/{token}"]
    LinkSent --> Expired["Expired (30)<br/>DraftOrderExpiryJob releases hold"]
    Open --> Cancelled["Cancelled (40)<br/>Releases inventory hold"]
    LinkSent --> Completed["Completed (20)<br/>Converted to Live Invoice"]
    Open --> Completed
```

- **Timed inventory holds & link expiry:** Set `ReserveInventory = true` and `ReserveInventoryMinutes` on `CreateDraftOrderDto` (default `1440` min = 24 hours; clamped `15–43,200` min, persisted as `DraftOrder.ReserveInventoryUntilUtc`). Payment link `ExpiryMinutes` on `GenerateDraftPaymentLinkParameters` defaults to `1440` min and clamps to `5–43,200` min. `DraftOrderExpiryJob` polls every 15 minutes to mark expired drafts and atomically release holds via `IDraftOrderService.ReleaseInventoryHoldAsync()`.
- **Hosted checkout link (`/checkout/draft/{token}`):** Rate-limited (`20 req/min/IP`). `GET /checkout/draft/{token}` (and multi-store prefixed `/{storePrefix}/checkout/draft/{token}`) serves a strictly **read-only** landing page—preventing email link scanners or prefetchers from mutating basket state or cookies—with an antiforgery-protected auto-submitting `POST /checkout/draft/{token}` form that pre-populates the shopper's locked basket in the draft's currency (failing closed with `503` if live FX conversion is unavailable when required) and redirects into checkout. Upon full payment, capture, or confirmed Purchase Order submission, `DraftOrderCheckoutCompletionHandler` (`1500`, listening on `PaymentCreatedNotification`, `PaymentCapturedNotification`, and `InvoiceSavedNotification`) marks the draft `Completed` and revokes its token.

## Backoffice Workflow

1. Open **Merchello → Sales → Orders → Draft Orders** and click **Create Draft Order**.
2. Click **Pick Customer** to select an existing customer (automatically populating contact details, `TaxExempt` status, and saved billing/shipping addresses with quick-apply dropdowns) or enter guest contact details and full Billing/Shipping addresses with Country & Region dropdowns.
3. Click **Pick Products** to add catalog products (automatically hydrating `TaxGroupId`, SKU, and cost of goods for taxable items) or **+ Add Custom Item** for bespoke lines, toggle per-line **Taxable**, enter a **PO Number**, toggle **Tax Exempt**, and optionally enable **Reserve Inventory**.
4. Click **Download Quote PDF** to send a formal branded quote (including store logo, VAT/tax registration number, and footer notes), **Generate Payment Link** (with custom expiry hours) to email a self-service checkout URL, or **Convert to Unpaid Invoice** / **Convert & Mark Paid** directly.

## Developer Usage (`IDraftOrderService`)

```csharp
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Services.Parameters;

var draft = await draftOrderService.CreateAsync(new CreateDraftOrderDto
{
    CustomerId = customer.Id,
    CurrencyCode = "GBP",
    Notes = "Q4 Wholesale Quote",
    LineItems =
    [
        new CreateDraftOrderLineItemDto
        {
            ProductId = product.Id,
            Name = product.Name ?? "Wholesale Item",
            Quantity = 25,
            UnitPrice = 18.50m
        }
    ]
}, createdBy: "sales@store.example", ct: cancellationToken);

var draftId = draft.ResultObject!.Id;

// 1. Download a formal Quote PDF
var quotePdf = await draftOrderService.RenderQuotePdfAsync(draftId, cancellationToken);

// 2. Generate a time-limited hosted payment link (/checkout/draft/{token})
var paymentLink = await draftOrderService.GeneratePaymentLinkAsync(
    new GenerateDraftPaymentLinkParameters { DraftOrderId = draftId, ExpiryMinutes = 7 * 24 * 60 },
    cancellationToken);

// 3. Or convert directly to a live Invoice (releases draft hold cleanly on conversion)
var converted = await draftOrderService.ConvertToInvoiceAsync(
    new ConvertDraftOrderParameters { DraftOrderId = draftId },
    cancellationToken);
```

## REST API Endpoints

| Surface | Endpoints |
| --- | --- |
| **Backoffice (`/umbraco/api/v1`)** | `GET /draft-orders`, `GET /draft-orders/{id}`, `POST /draft-orders`, `PUT /draft-orders/{id}`, `POST /draft-orders/{id}/payment-link`, `POST /draft-orders/{id}/convert`, `POST /draft-orders/{id}/cancel`, `DELETE /draft-orders/{id}`, `GET /draft-orders/{id}/quote-pdf` *(requires `OrdersExport`)* |
| **Public Checkout** | `GET /checkout/draft/{token}` (read-only landing page, plus `/{storePrefix}/checkout/draft/{token}`), `POST /checkout/draft/{token}` (antiforgery form submit → checkout redirect, plus `/{storePrefix}/checkout/draft/{token}`), `GET /api/merchello/checkout/draft/{token}`, `POST /api/merchello/checkout/draft/{token}/start` |

- **`Umbraco.Automate`:** Triggers on `Draft Order Created` / `Draft Order Converted`, plus the **`Create Draft Order Payment Link`** action.
- **`Umbraco.AI`:** Copilot tools `merchello_get_draft_order` and `merchello_search_draft_orders`.

## Related Guides

- [Orders Overview](orders-overview.md) · [Manual Orders](manual-orders.md) · [Payment Links](../payments/payment-links.md) · [Customer Statements](statements.md)
