---
title: Draft Orders & B2B Quotes
description: Build staff-created quotes and B2B draft orders with custom line items, negotiated discounts, expiration dates, payment links, and one-click conversion to live invoices.
---

# Draft Orders &amp; B2B Quotes

Phone orders, wholesale quotes, and custom-engineered B2B requests shouldn't clog your live invoice ledger or reserve warehouse stock before the customer approves the price.

Merchello's **Draft Orders** workspace lets sales staff assemble editable quotes with catalog items, custom line items, negotiated discounts, shipping quotes, and optional expiration windows—then email a hosted **Payment Link** or convert the approved draft into a live Invoice with one click.

## Draft-to-Invoice Lifecycle

```mermaid
flowchart LR
    Draft["1. Draft Created\n(Backoffice or API)\nZero stock reserved"] --> Sent["2. Quote / Payment Link Sent\nOptional ExpiresAtUtc"]
    Sent --> Expired["DraftOrderExpiryJob\nMarks Expired if past window"]
    Sent --> Approved["3. Customer Approves or Pays"]
    Approved --> Converted["4. Converted to Live Invoice\nDraftOrderConvertedNotification\nInventory Reserved + Payment Recorded"]
```

## Merchant Setup (Backoffice First)

1. Open **Merchello &gt; Sales &gt; Draft Orders** and click **New Draft Order**.
2. Select an existing **Customer** (or enter billing/shipping details), add catalog products or custom quote lines, apply manual discounts, and set an optional **Expiration Date**.
3. Click **Generate Payment Link** to send a secure checkout/payment URL to the customer—or click **Convert to Invoice** directly when the customer approves on Net-30 account terms.
4. Expired drafts are automatically transitioned by the cluster-safe `DraftOrderExpiryJob` background worker without manual cleanup.

## Developer Customization (C#)

```csharp
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Services.Parameters;

var draft = await draftOrderService.CreateAsync(new CreateDraftOrderDto
{
    CustomerId = customer.Id,
    CurrencyCode = "GBP",
    Notes = "Q3 Wholesale Quote",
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

// Optional: generate a time-limited checkout payment link (e.g., 14 days)
var paymentLink = await draftOrderService.GeneratePaymentLinkAsync(
    new GenerateDraftPaymentLinkParameters
    {
        DraftOrderId = draft.ResultObject!.Id,
        ExpiryMinutes = 14 * 24 * 60
    },
    cancellationToken);

// Or convert the approved draft directly to a live Merchello Invoice
var converted = await draftOrderService.ConvertToInvoiceAsync(
    new ConvertDraftOrderParameters { DraftOrderId = draft.ResultObject!.Id },
    cancellationToken);
```

### AI &amp; Automation Integration

- **`Umbraco.Automate`:** Trigger workflows on `Draft Order Created` and `Draft Order Converted`, or automate quote follow-ups with the **`Create Draft Order Payment Link`** action.
- **`Umbraco.AI`:** Inspect quotes in Copilot using `GetDraftOrderTool` and `SearchDraftOrdersTool`.

## Related Guides

- [Orders Overview](orders-overview.md)
- [Manual Orders](manual-orders.md)
- [Payment Links](../payments/payment-links.md)
- [Customer Statements](statements.md)
