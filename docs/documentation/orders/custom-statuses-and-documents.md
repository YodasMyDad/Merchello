---
title: Custom Order Statuses & Print/Export Templates
description: Define custom fulfillment sub-statuses (with email/webhook/Automate triggers) and generate PDF Invoices, Packing Slips, Pick Lists, and CSV/XML exports.
---

# Custom Order Statuses &amp; Print/Export Templates

Every warehouse and workshop has its own workflow stages—*Awaiting Engraving*, *Customs Inspection*, *Quality Check*, or *Ready for Courier Collection*—and needs branded **PDF Invoices, Packing Slips, Pick Lists**, and **CSV/XML exports** for ERP/accounting teams.

Merchello adds **Custom Order Sub-Statuses** cleanly alongside core `OrderStatus` values (zero breaking changes to existing order enums) and ships a built-in **Document &amp; Export Template Engine** powered by PDFsharp (MIT) with full **Product Bundle component explosion**.

## Status &amp; Document Generation Flow

```mermaid
flowchart LR
    Order["Order in Backoffice\nCore Status: Processing"] --> Sub["Assign Custom Sub-Status\n(e.g., 'awaiting-engraving')"]
    Sub --> Notify["OrderCustomStatusChangedNotification\nOptional Email Topic + Webhook Topic\n+ Umbraco Automate Trigger"]
    Order --> Docs["Document Templates\nSettings &gt; Document Templates"]
    Docs --> Print["IOrderDocumentRenderer\nPDF Invoice, Packing Slip (with Bundle Components), Pick List"]
    Docs --> Export["IOrderExportRenderer\nCSV &amp; XML Batch Order Exports"]
```

## Merchant Setup (Backoffice First)

### Custom Order Sub-Statuses
1. Navigate to **Merchello &gt; Settings &gt; Order Statuses**.
2. Click **Add Custom Status**, set a **Name**, **Alias**, badge **Color**, and **Mapped Core Status** (`Pending`, `Processing`, `ReadyToShip`, `Shipped`, `Completed`, etc.).
3. Optionally link a **Trigger Email Topic** or **Trigger Webhook Topic** so moving an order to that sub-status notifies the customer or external system automatically.
4. Change an order's sub-status inline on any Order detail screen—or automatically via the `Set Order Custom Status` action in **Umbraco Automate**.

### Print &amp; Export Templates
1. Navigate to **Merchello &gt; Settings &gt; Document Templates**.
2. Edit built-in templates or create custom **Print** (`PDF` / `HTML`) or **Export** (`CSV` / `XML`) templates bound to `Invoice` or `Order` entities.
3. Download single documents directly from the **Order Detail** action menu, or batch-print/export selected orders from the Orders list.

!!! tip "Automatic Bundle Explosion on Packing Slips"
    For orders containing `ExplodeComponents` Product Bundles, built-in Packing Slip and Pick List templates automatically display each underlying component SKU and total pick quantity so warehouse staff never miss an item.

## Developer Customization (C#)

### Custom PDF Renderer (`IOrderDocumentRenderer`)

```csharp
// Inject IOrderDocumentRenderer to render any saved template for an Invoice or Order
var pdf = await orderDocumentRenderer.RenderAsync(
    new RenderOrderDocumentParameters
    {
        TemplateAlias = "uk-vat-invoice",
        InvoiceId = invoiceId
    },
    cancellationToken);
// pdf.Content (byte[]), pdf.ContentType ("application/pdf"), pdf.FileName
```

### Custom Invoice Number Formatting (`IInvoiceNumberGenerator`)

Configure invoice prefixes and token templates (`INV-{YYYY}-{MM}-{SEQ:0000}`) directly in **Settings &gt; Store**, or replace `IInvoiceNumberGenerator` in DI for ERP-synchronized numbering sequences.

## Related Guides

- [Orders Overview](orders-overview.md)
- [Product Bundles](../products/bundles.md)
- [PDF Generation](../advanced/pdf-generation.md)
- [Automation Triggers](../automation/triggers.md)
