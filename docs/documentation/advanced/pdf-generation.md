---
description: Generate PDF documents in Merchello using PDFsharp through IPdfService and domain services such as customer statements.
---

# PDF Generation

Merchello generates PDFs using **PDFsharp** (pure .NET, no native binaries). Rendering is split into two layers:

1. **`IPdfService` (`PdfService`, singleton)** — reusable document, page, header, table, footer, and drawing primitives.
2. **Domain services (e.g., `IStatementService` / `StatementService`, scoped)** — compose business data into PDFs using `IPdfService`.

## `IPdfService` Reference

### Document, Header, Table, Footer & Primitives

| Method | Signature / Behavior |
| --- | --- |
| `CreateDocument` | `CreateDocument(string title, PdfPageSize pageSize = PdfPageSize.A4)` — initializes `PdfDocument` metadata (`Author = "Merchello"`). |
| `AddPage` | `AddPage(PdfDocument document)` — adds an A4 page and returns `(PdfPage Page, XGraphics Graphics)`. |
| `DrawHeader` | `DrawHeader(graphics, page, title, companyName, companyAddress?)` — draws title top-left, company name/multi-line address top-right, separator line, and returns the next `Y` coordinate. |
| `DrawTable` | `DrawTable(graphics, startY, columns, rows, leftMargin = 40)` — draws gray header (`0.9`), alternating row shading (`0.97`), cell alignment (`Left`/`Center`/`Right`), automatic word-wrapping (breaking on spaces, `-`, `_`, `/`, `.`), bottom border, and returns `Y + 10`. |
| `DrawFooter` | `DrawFooter(graphics, page, pageNumber, totalPages, generatedDate)` — draws `Page X of Y` centered and `Generated: dd MMM yyyy HH:mm` right-aligned. |
| `DrawText` | `DrawText(graphics, text, x, y, font?, brush?)` — defaults to `Fonts.Body` and `XBrushes.Black`. |
| `DrawLine` | `DrawLine(graphics, y, leftMargin, rightMargin, page, thickness = 0.5)` — draws a light-gray horizontal rule. |
| `SaveToBytes` | `SaveToBytes(PdfDocument document)` — serializes to `byte[]`. |

### Fonts & Margins

`PdfService` registers `EmbeddedFontResolver` (in its static constructor if `GlobalFontSettings.FontResolver` is unset) using embedded **Liberation Sans** (metrically compatible with Arial), ensuring identical output on Windows, macOS, Linux, and Docker without system fonts.

| Property (`pdfService.Fonts`) | Size | Style | Typical Use |
| --- | --- | --- | --- |
| `Title` | 18 pt | Bold | Document title |
| `Subtitle` | 14 pt | Bold | Section headings / company name |
| `Body` / `BodyBold` | 10 pt | Regular / Bold | Body text and labels |
| `Small` | 8 pt | Regular | Addresses, footers, metadata |
| `TableHeader` / `TableBody` | 9 pt | Bold / Regular | Table headers and cells |

Default margins (`pdfService.Margins`): `40` pt on all four sides (`Left`, `Right`, `Top`, `Bottom`).

## Customer Statements (`IStatementService`)

`StatementService` builds account statements with header, statement period/payment terms, billing address (from most recent invoice), account summary boxes (opening balance, closing balance, credit limit), chronological transaction table, and aging summary (shown when `Aging.Total > 0`).

- **Transaction mapping:** Invoices → **Debit**, Payments → **Credit**, Refunds/Partial Refunds → **Debit** (absolute amount), each with a running balance.
- **Aging buckets:** `Current (0-30 days)`, `31-60 days`, `61-90 days`, `Over 90 days`, and `Total Due`.
- **Store branding:** Automatically reads store name and address from `IMerchelloStoreSettingsService`, overridable via `CompanyName` and `CompanyAddress`.

```csharp
var parameters = new GenerateStatementParameters
{
    CustomerId = customerId,
    PeriodStart = new DateTime(2026, 1, 1),
    PeriodEnd = new DateTime(2026, 3, 31),
    CompanyName = "Acme Ltd",
    CompanyAddress = "123 High Street\nLondon"
};

byte[] pdfBytes = await statementService.GenerateStatementPdfAsync(parameters, ct);
return File(pdfBytes, "application/pdf", "statement-q1-2026.pdf");

// Or fetch raw data without rendering PDF:
CustomerStatementDto statement = await statementService.GetStatementDataAsync(parameters, ct);
```

`IStatementService` also provides `GetOutstandingInvoicesForCustomerAsync`, `GetOutstandingBalanceAsync`, and `GetOutstandingInvoicesPagedAsync`.

## Building Custom PDFs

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
            new("SKU", 100),
            new("Item", 250),
            new("Qty", 60, PdfTextAlignment.Right)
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
    Combine `IPdfService` with the [Actions System](actions-system.md) (`ActionBehavior.Download`) to expose custom PDF downloads directly in the backoffice.

## Key Files

| File | Description |
| --- | --- |
| `src/Merchello.Core/Shared/Services/PdfService.cs` | `IPdfService` implementation |
| `src/Merchello.Core/Shared/Services/Interfaces/IPdfService.cs` | Service contract |
| `src/Merchello.Core/Shared/Services/EmbeddedFontResolver.cs` | Embedded Liberation Sans font resolver |
| `src/Merchello.Core/Shared/Services/Models/PdfFonts.cs` | Font set (`PdfMargins`, `PdfTableColumn`, `PdfTextAlignment`, `PdfPageSize` in same folder) |
| `src/Merchello.Core/Accounting/Services/StatementService.cs` | Customer statement PDF & outstanding balances |
