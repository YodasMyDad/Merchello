---
title: Custom Order Statuses, Print/Export Templates & PDF Generation
description: Define custom fulfilment sub-statuses with email/webhook/Automate triggers, render PDF Invoices/Packing Slips/Pick Lists and CSV/XML exports, and build custom PDFsharp documents via IPdfService.
---

# Custom Order Statuses, Document Templates &amp; PDF Generation

Merchello layers **Custom Order Sub-Statuses** cleanly alongside core `OrderStatus` values (zero breaking changes to order enums) and ships a **Document &amp; Export Template Engine** plus reusable **PDFsharp** (`IPdfService`) primitives—pure .NET with embedded **Liberation Sans** fonts and zero native binaries.

```mermaid
flowchart LR
    Order["Order in Backoffice\nCore Status: Processing"] --> Sub["Assign Custom Sub-Status\n(e.g., 'awaiting-engraving')"]
    Sub --> Notify["OrderCustomStatusChangedNotification\nOptional Email Topic + Webhook Topic\n+ Umbraco Automate Trigger"]
    Order --> Docs["Document Templates<br/>Store Settings &gt; Document Templates"]
    Docs --> Print["IOrderDocumentRenderer\nPDF Invoice, Packing Slip (with Bundle Components), Pick List"]
    Docs --> Export["IOrderExportRenderer\nCSV &amp; XML Batch Order Exports"]
```

## Custom Order Sub-Statuses (`CustomOrderStatus`)

1. Open **Merchello &rarr; Configuration &amp; Developer &rarr; Store Settings &rarr; Order Statuses** and click **+ Add Custom Status**.
2. Configure **Name**, **Alias**, badge **Color**, and **Mapped Core Status** (`Pending`, `ReadyToFulfill`, `Processing`, `PartiallyShipped`, `Shipped`, `Completed`, `Cancelled`, `OnHold`).
3. Optionally bind a **Trigger Email Topic** or **Trigger Webhook Topic** (`order.custom_status_changed` / `OrderCustomStatusChangedNotification`).
4. Assign sub-statuses inline on Order Detail or automate them via the `Set Order Custom Status` action in **Umbraco Automate** ([Automation Triggers](../automation/triggers.md)).

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-root?tab=order-statuses</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Custom Order Sub-Statuses in Store Settings](../assets/screenshots/backoffice-custom-order-statuses.png){ loading=lazy }

<figcaption><strong>Custom Order Sub-Statuses:</strong> Layer operational stages (like <em>Awaiting Quality Check</em>) onto core statuses without breaking fulfilment state machines.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-root?tab=document-templates</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Print and Export Document Templates](../assets/screenshots/backoffice-document-templates.png){ loading=lazy }

<figcaption><strong>Print &amp; Export Templates:</strong> Manage built-in PDF invoices, packing slips, CSV/XML exports, or register custom Razor templates under <code>~/Views/Merchello/Print/</code>.</figcaption>
</figure>
</div>

## Print &amp; Export Templates (`DocumentTemplate`)

1. Open **Merchello &rarr; Configuration &amp; Developer &rarr; Store Settings &rarr; Document Templates** to customize built-in PDF templates (with one-click **Reset to Default**) or create custom **Print** (`PDF` / `HTML`) and **Export** (`CSV` / `XML` / `JSON`) templates bound to `Invoice`, `Order`, or `Shipment`.
2. **Structured PDF Customizer (`DocumentTemplate.PdfSettings`):** Every Print PDF template (including built-in **Invoice**, **Packing Slip**, and **Warehouse Pick List**) supports per-template **Paper Size** (`A4`, `US Letter`, `US Legal`), **Custom Document Title**, **Logo Override** (via Umbraco Media Picker, falling back to Store Logo), **Accent Colour**, **Tax / VAT Registration ID Override**, **Payment Status Stamp** toggle, **Custom Header Text**, **Bank / Wire Transfer Details**, **Custom Footer Text**, and individual **Column &amp; Section Toggles** (`SKU`, `Quantity`, `Unit Price`, `Tax %`, `Line Total`, `Addresses`, `Order Metadata`, `Totals`).
3. **Editable HTML-to-PDF Templates (`DocumentTemplate.TemplateContent`):** Leave `TemplateContent` blank to use the native structured PDF layout, or enter clean HTML with `{{token}}` placeholders (e.g., `{{invoice.invoiceNumber}}`, `{{store.name}}`) and native structured blocks (`{{block:addresses}}`, `{{block:lineItems}}`, `{{block:totals}}`, `{{block:bankDetails}}`, `{{block:orderMeta}}`, protected against second-order injection via per-render cryptographic nonces)—or load one-click **Invoice**, **Packing Slip**, or **Gift Receipt** starter presets. Custom HTML templates with `OutputFormat.Pdf` are sanitized and converted directly into multi-page PDFsharp PDFs (`IDocumentHtmlToPdfRenderer`, scoping Packing Slips per order with exploded bundle components and zero headless browser dependencies), while `OutputFormat.Html` continues returning `text/html; charset=utf-8` verbatim. For CSV exports, select from the canonical 18-column catalog (`GET /umbraco/api/v1/document-templates/csv-columns`, including `TrackingNumbers`) in `TemplateContent`.
4. **Live Sample Preview:** Click **Preview** in the Document Templates table or inside the customizer modal (`POST /umbraco/api/v1/document-templates/preview`) to inspect rendered PDF, HTML, or custom CSV output against sample order data (with an optional **Hide Prices** toggle) before saving.
5. **Automatic bundle explosion &amp; batch actions:** Download single documents from **Order Detail** or batch-print/export from the Orders list. Packing Slip and Pick List templates automatically expand `ExplodeComponents` Product Bundles into underlying component SKUs and pick quantities ([Product Bundles](../products/bundles.md)).

```csharp
// Render a PDF invoice, packing slip, or batch print pack via IOrderDocumentRenderer
var pdf = await orderDocumentRenderer.RenderInvoicePdfAsync(
    invoiceId, templateAlias: "uk-vat-invoice", ct: cancellationToken);
// pdf.Content (byte[]), pdf.ContentType ("application/pdf"), pdf.FileName
```

Use `IOrderExportRenderer` for batch CSV/XML exports. Configure invoice number templates (`INV-{YYYY}-{MM}-{SEQ:0000}`) in **Configuration &amp; Developer &rarr; Store Settings &rarr; Store**, or replace `IInvoiceNumberGenerator` in DI for ERP-synchronized numbering.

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
| `DrawFooter` | `DrawFooter(graphics, page, pageNumber, totalPages, generatedDate, footerNotes?)`: optional wrapped multi-line footer notes above a subtle divider, plus `Page X of Y` centered and `Generated: dd MMM yyyy HH:mm` right-aligned. |
| `DrawText` | `DrawText(graphics, text, x, y, font?, brush?)`: defaults to `Fonts.Body` and `XBrushes.Black`. |
| `DrawLine` | `DrawLine(graphics, y, leftMargin, rightMargin, page, thickness = 0.5)`: light-gray horizontal rule. |
| `SaveToBytes` | `SaveToBytes(PdfDocument document)`: serializes to `byte[]`. |

### Embedded Fonts (`Liberation Sans`) &amp; Margins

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
| `src/Merchello.Core/Shared/Services/PdfService.cs` / `Interfaces/IPdfService.cs` | `IPdfService` implementation &amp; contract |
| `src/Merchello.Core/Shared/Services/EmbeddedFontResolver.cs` | Embedded Liberation Sans font resolver |
| `src/Merchello.Core/Shared/Services/Models/PdfFonts.cs` | Font set (`PdfMargins`, `PdfTableColumn`, `PdfTextAlignment`, `PdfPageSize` in same folder) |
| `src/Merchello.Core/Accounting/Services/StatementService.cs` | Customer statement PDF &amp; outstanding balances |

## Related Guides

- [Orders Overview](orders-overview.md) · [Customer Statements](statements.md) · [Product Bundles](../products/bundles.md) · [Automation Triggers](../automation/triggers.md)
