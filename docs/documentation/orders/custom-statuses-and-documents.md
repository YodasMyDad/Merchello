---
title: Custom Order Statuses, Print/Export Templates & PDF Generation
description: Define custom fulfilment sub-statuses with email/webhook/Automate triggers, render PDF Invoices/Packing Slips/Pick Lists and CSV/XML exports, and build custom PDFsharp documents via IPdfService.
---

# Custom Order Statuses, Document Templates & PDF Generation

Merchello layers **Custom Order Sub-Statuses** cleanly alongside core `OrderStatus` values (zero breaking changes to order enums) and ships a **Document & Export Template Engine** plus reusable **PDFsharp** (`IPdfService`) primitives—pure .NET with embedded **Liberation Sans** fonts and zero native binaries.

```mermaid
flowchart LR
    Order["Order in Backoffice<br/>Core Status: Processing"] --> Sub["Assign Custom Sub-Status<br/>(e.g., 'awaiting-engraving')"]
    Sub --> Notify["OrderCustomStatusChangedNotification<br/>Optional Email Topic + Webhook Topic<br/>+ Umbraco Automate Trigger"]
    Order --> Docs["Document Templates<br/>Store Settings → Orders & Documents → Document Templates"]
    Docs --> Print["IOrderDocumentRenderer<br/>PDF Invoice, Packing Slip (with Bundle Components), Pick List"]
    Docs --> Export["IOrderExportRenderer<br/>CSV & XML Batch Order Exports"]
```

## Custom Order Sub-Statuses (`CustomOrderStatus`)

1. Open **Merchello → Configuration → Store Settings → Orders & Documents → Order Statuses** and click **+ Add Custom Status**.
2. Configure **Name**, **Alias**, badge **Color**, and **Mapped Core Status** (all 10 `OrderStatus` values: `Pending`, `AwaitingStock`, `ReadyToFulfill`, `Processing`, `PartiallyShipped`, `Shipped`, `Completed`, `Cancelled`, `OnHold`, `FulfilmentFailed`). A status that moves the order to `Shipped` or `Completed` takes the items from stock when no shipment did; one that is only named "Shipped" changes no stock.
3. Optionally bind a **Trigger Email Topic** or **Trigger Webhook Topic** (`order.custom_status_changed` / `OrderCustomStatusChangedNotification`).
4. Assign sub-statuses inline on Order Detail or automate them via the `Set Order Custom Status` action in **Umbraco Automate** ([Automation Triggers](../automation/triggers.md)).

**A custom status is a label.** If it stands for another core status than the order has, Order Detail asks whether to **change the order status too** or **change the label only**. Stock, emails, webhooks and fulfilment only follow the core status. The bulk action on the orders list always changes both. In the API, `syncMappedOrderStatus` is `false` unless you set it.

**An order on hold stays on hold.** It only gets the label, also in the bulk action, an automation or an API call that asks for more. Use [**Release hold**](order-holds.md) to let the order go on. A custom status that stands for `Cancelled` still cancels the order. The bulk action says how many orders stayed on hold, and `PUT /orders/{orderId}/custom-status` returns `orderStayedOnHold: true`.

The name of a custom status and the reason you give for it are for staff. They are on the timeline, but not in the customer's order status email. The `order.custom_status_changed` webhook does contain both, because it goes to your own systems. Do not point it at a system that shows them to customers. The reason of an automation is only on the timeline.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-settings-orders/edit/orders/view/order-statuses</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Custom Order Sub-Statuses in Store Settings](../assets/screenshots/backoffice-custom-order-statuses.png){ loading=lazy }

<figcaption><strong>Custom Order Sub-Statuses:</strong> Layer draggable operational stages (like <em>Awaiting Engraving</em> or <em>Quality Check</em>) onto core statuses without breaking fulfilment state machines.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-settings-orders/edit/orders/view/document-templates</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Print and Export Document Templates](../assets/screenshots/backoffice-document-templates.png){ loading=lazy }

<figcaption><strong>Print &amp; Export Templates:</strong> Manage built-in PDF invoices, packing slips, CSV/XML exports, or register custom Razor templates under <code>~/Views/Merchello/Print/</code>.</figcaption>
</figure>
</div>

## Print & Export Templates (`DocumentTemplate`)

1. Open **Merchello → Configuration → Store Settings → Orders & Documents → Document Templates** to customize built-in PDF templates (with one-click **Reset to Default**) or create custom **Print** (`PDF` / `HTML`) and **Export** (`CSV` / `XML` / `JSON`) templates bound to `Invoice`, `Order`, or `Shipment`. Optional custom `.cshtml` Razor views must reside under `~/Views/Merchello/Print/` (for print templates) or `~/Views/Merchello/Export/` (for export templates).
2. **Structured PDF Customizer (`DocumentTemplate.PdfSettings`):** Every Print PDF template (including built-in **Invoice**, **Packing Slip**, and **Warehouse Pick List**) supports per-template **Paper Size** (`A4`, `US Letter`, `US Legal`), **Custom Document Title**, **Logo Override** (via Umbraco Media Picker, falling back to Store Logo), **Accent Colour**, **Tax / VAT Registration ID Override**, **Payment Status Stamp** toggle, **Custom Header Text**, **Bank / Wire Transfer Details**, **Custom Footer Text**, and individual **Column & Section Toggles** (`SKU`, `Quantity`, `Unit Price`, `Tax %`, `Line Total`, `Addresses`, `Order Metadata`, `Totals`).
3. **Editable HTML-to-PDF Templates (`DocumentTemplate.TemplateContent`):** Leave `TemplateContent` blank to use the native structured PDF layout, or enter clean HTML with `{{token}}` placeholders (e.g., `{{invoice.invoiceNumber}}`, `{{store.name}}`) and native structured blocks (`{{block:addresses}}`, `{{block:lineItems}}`, `{{block:totals}}`, `{{block:bankDetails}}`, `{{block:orderMeta}}`, protected against second-order injection via per-render cryptographic nonces)—or load one-click **Invoice**, **Packing Slip**, or **Gift Receipt** starter presets. Custom HTML templates with `DocumentOutputFormat.Pdf` are sanitized and converted directly into multi-page PDFsharp PDFs (`IDocumentHtmlToPdfRenderer`, scoping Packing Slips per order with exploded bundle components and zero headless browser dependencies), while `DocumentOutputFormat.Html` continues returning `text/html; charset=utf-8` verbatim. For CSV exports, select from the canonical 20-column catalog (`GET /umbraco/api/v1/document-templates/csv-columns`, including `TrackingNumbers`, `PricesIncludeTax` and `AdjustmentsAfterTax`) in `TemplateContent`.
4. **Live Sample Preview:** Click **Preview** in the Document Templates table or inside the customizer modal (`POST /umbraco/api/v1/document-templates/preview`) to inspect rendered Print (`PDF` / `HTML`) or **CSV-only** Export output against sample order data (with an optional **Hide Prices** toggle for Print templates) before saving. (`XML` and `JSON` export templates are not supported by the live sample preview endpoint.)
5. **Automatic bundle explosion & batch actions:** Download single documents from **Order Detail** or batch-print/export from the Orders list. Packing Slip and Pick List templates automatically expand `ExplodeComponents` Product Bundles into underlying component SKUs and pick quantities ([Product Bundles](../products/bundles.md)). The template chosen at first is the default **Order** template, then the default **Shipment** template, then the default **Invoice** template: each kind of document has its own default. Make your packing slip the default to print it from the list, and clear **Default** on it to print invoices again. `RenderBatchPrintAsync` and `RenderExportAsync` use the same order when no template is named.

```csharp
// Render a PDF invoice, packing slip, or batch print pack via IOrderDocumentRenderer
var pdf = await orderDocumentRenderer.RenderInvoicePdfAsync(
    invoiceId, templateAlias: "uk-vat-invoice", ct: cancellationToken);
// pdf.Content (byte[]), pdf.ContentType ("application/pdf"), pdf.FileName
```

Use `IOrderExportRenderer` for batch CSV/XML/JSON exports. Configure invoice number templates (`INV-{Year}-{Month}-{Seq:D4}`) in **Merchello → Configuration → Store Settings → General & Policies → Store & Currency**, or replace `IInvoiceNumberGenerator` in DI for ERP-synchronized numbering.

## PDF Generation (`IPdfService`)

PDF rendering is split into two layers:

1. **`IPdfService` (`PdfService`, singleton):** reusable PDFsharp document, page, header, table, footer, and drawing primitives.
2. **Domain services (scoped):** e.g., `IOrderDocumentRenderer` (invoices/packing slips/pick lists) and `IStatementService` (B2B customer statements with aging summaries; see [Customer Statements](statements.md)).

### `IPdfService` Methods

| Method | Signature / Behaviour |
|--------|-----------------------|
| `CreateDocument` | `CreateDocument(string title, PdfPageSize pageSize = PdfPageSize.A4)`: sets `PdfDocument` metadata (`Author = "Merchello"`) and binds the default page size (`A4`, `Letter`, or `Legal`). |
| `AddPage` | `AddPage(PdfDocument document)` / `AddPage(PdfDocument document, PdfPageSize pageSize)`: adds a page sized to `A4`, `Letter`, or `Legal` and returns `(PdfPage Page, XGraphics Graphics)`. |
| `DrawHeader` | `DrawHeader(graphics, page, title, companyName, companyAddress?, branding?)`: title top-left, optional proportionally scaled store/template logo (`PdfHeaderBranding.LogoBytes`), colored status stamp pill (`PdfStatusStamp`), company/address + optional `VAT / Tax Reg` line top-right, divider line, returns next `Y`. |
| `DrawTable` | `DrawTable(graphics, startY, columns, rows, leftMargin = 40)` / `DrawTable(..., string? accentColorHex)`: gray or accent-tinted header, alternating row shading (`0.97`), cell alignment (`Left`/`Center`/`Right`), automatic word-wrapping (breaks on spaces, `-`, `_`, `/`, `.`), bottom border, returns `Y + 10`. |
| `DrawPaginatedTable` | `DrawPaginatedTable(document, page, graphics, startY, columns, rows, leftMargin, accentColorHex, footerReservedHeight, drawContinuationHeader, onPageAdded?)`: automatically paginates onto continuation pages before colliding with the reserved footer height, repeating the table header on each new page, and returns `(PdfPage Page, XGraphics Graphics, double NextY)`. |
| `DrawFooter` | `DrawFooter(graphics, page, pageNumber, totalPages, generatedDate, footerNotes?)`: optional wrapped multi-line footer notes above a subtle divider, plus `Page X of Y` centered and `Generated: dd MMM yyyy HH:mm` right-aligned. |
| `MeasureFooterHeight` | `MeasureFooterHeight(graphics, page, footerNotes?)`: measures the reserved vertical height (in points) needed at the bottom of a page for the footer and optional wrapped notes, including spacing above the divider. |
| `MeasureWrappedTextHeight` | `MeasureWrappedTextHeight(graphics, text, maxWidth, font?, lineHeight = 14.0)`: measures the vertical height (in points) required to render word-wrapped multi-line text within `maxWidth`. |
| `DrawWrappedText` | `DrawWrappedText(graphics, text, x, startY, maxWidth, font?, brush?, lineHeight = 14.0)`: draws word-wrapped multi-line text within `maxWidth` and returns the next `Y` position below the text. |
| `DrawText` | `DrawText(graphics, text, x, y, font?, brush?)`: defaults to `Fonts.Body` and `XBrushes.Black`. |
| `DrawLine` | `DrawLine(graphics, y, leftMargin, rightMargin, page, thickness = 0.5)`: light-gray horizontal rule. |
| `SaveToBytes` | `SaveToBytes(PdfDocument document)`: serializes to `byte[]`. |

### Embedded Fonts (`Liberation Sans`) & Margins

`PdfService` registers `EmbeddedFontResolver` in its static constructor (when `GlobalFontSettings.FontResolver` is unset) using embedded **Liberation Sans** (metrically compatible with Arial), guaranteeing identical output across Windows, macOS, Linux, and Docker without system fonts. Default `pdfService.Margins`: `40` pt on `Left`, `Right`, `Top`, `Bottom`.

| Property (`pdfService.Fonts`) | Size | Style | Typical Use |
|-------------------------------|------|-------|-------------|
| `Title` | 18 pt | Bold | Document title |
| `Subtitle` | 14 pt | Bold | Section headings / company name |
| `Body` / `BodyBold` | 10 pt | Regular / Bold | Body text and labels |
| `Small` | 8 pt | Regular | Addresses, footers, metadata |
| `TableHeader` / `TableBody` | 9 pt | Bold / Regular | Table headers and cells |

### Building Custom PDFs

```csharp
public class PackingSlipService(IPdfService pdfService)
{
    public byte[] GeneratePackingSlip(Order order, string companyName)
    {
        var document = pdfService.CreateDocument("Packing Slip");
        var (page, graphics) = pdfService.AddPage(document);

        var y = pdfService.DrawHeader(graphics, page, "Packing Slip", companyName);
        pdfService.DrawText(graphics, $"Order: {order.Id}", pdfService.Margins.Left, y, pdfService.Fonts.BodyBold);
        y += 20;

        List<PdfTableColumn> columns =
        [
            new("SKU", 100), new("Item", 250), new("Qty", 60, PdfTextAlignment.Right)
        ];
        var rows = (order.LineItems ?? [])
            .Where(li => li.LineItemType == LineItemType.Product)
            .Select(li => new[] { li.Sku ?? "", li.Name ?? "", li.Quantity.ToString() })
            .ToList();

        pdfService.DrawTable(graphics, y, columns, rows);
        pdfService.DrawFooter(graphics, page, pageNumber: 1, totalPages: 1, generatedDate: DateTime.UtcNow);
        return pdfService.SaveToBytes(document);
    }
}
```

!!! tip
    Pair `IPdfService` with the [Actions System](../advanced/actions-system.md) (`ActionBehavior.Download`) to expose custom PDF downloads directly in the backoffice.

### Key Files

| File | Description |
|------|-------------|
| `src/Merchello.Core/Shared/Services/PdfService.cs` / `Interfaces/IPdfService.cs` | `IPdfService` implementation & contract |
| `src/Merchello.Core/Shared/Services/EmbeddedFontResolver.cs` | Embedded Liberation Sans font resolver |
| `src/Merchello.Core/Shared/Services/Models/PdfFonts.cs` | Font set (`PdfMargins`, `PdfTableColumn`, `PdfTextAlignment`, `PdfPageSize` in same folder) |
| `src/Merchello.Core/Accounting/Services/StatementService.cs` | Customer statement PDF & outstanding balances |

## Related Guides

- [Orders Overview](orders-overview.md) · [Customer Statements](statements.md) · [Product Bundles](../products/bundles.md) · [Automation Triggers](../automation/triggers.md)
