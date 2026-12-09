---
title: Draft Orders & B2B Quotes
description: Build staff-created quotes and B2B draft orders with custom line items, negotiated discounts, expiration dates, payment links, and one-click conversion to live invoices.
---

# Draft Orders &amp; B2B Quotes

Build staff-created phone orders, wholesale quotes, and B2B drafts without polluting live invoices or prematurely reserving stock—then email a hosted payment link (`/checkout/draft/{token}`) or convert directly to a live `Invoice`.

```mermaid
flowchart LR
    Draft["1. Draft Created\n(Backoffice or API)\nZero stock reserved"] --> Sent["2. Quote / Payment Link Sent\nOptional ExpiresAtUtc"]
    Sent --> Expired["DraftOrderExpiryJob\nMarks Expired if past window"]
    Sent --> Approved["3. Customer Approves or Pays"]
    Approved --> Converted["4. Converted to Live Invoice\nDraftOrderConvertedNotification\nInventory Reserved + Payment Recorded"]
```

## Backoffice Workflow

1. Open **Merchello → Sales → Draft Orders** and click **New Draft Order**.
2. Pick an existing **Customer** (or enter billing/shipping details), add catalog or custom lines, apply negotiated discounts, and set an optional **Expiration Date**.
3. Click **Generate Payment Link** to send a timed checkout URL, or **Convert to Invoice** immediately for Net-30 account terms.
4. `DraftOrderExpiryJob` expires timed links and releases any draft inventory holds automatically; `DraftOrderCheckoutCompletionHandler` (`1500`) completes the draft and revokes the link upon settlement.

## Developer Usage (`IDraftOrderService`)

```csharp
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Services.Parameters;

var draft = await draftOrderService.CreateAsync(new CreateDraftOrderDto
{
    CustomerId = customer.Id,
    CurrencyCode = "GBP",
    Notes = "Q3 Wholesale Quote",
    LineItems = [new CreateDraftOrderLineItemDto { ProductId = product.Id, Name = product.Name ?? "Wholesale Item", Quantity = 25, UnitPrice = 18.50m }]
}, createdBy: "sales@store.example", ct: cancellationToken);

// Optional: generate a time-limited payment link (e.g. 14 days)
var paymentLink = await draftOrderService.GeneratePaymentLinkAsync(
    new GenerateDraftPaymentLinkParameters { DraftOrderId = draft.ResultObject!.Id, ExpiryMinutes = 14 * 24 * 60 },
    cancellationToken);

// Or convert directly to a live Invoice
var converted = await draftOrderService.ConvertToInvoiceAsync(
    new ConvertDraftOrderParameters { DraftOrderId = draft.ResultObject!.Id },
    cancellationToken);
```

- **`Umbraco.Automate`:** Triggers on `Draft Order Created` / `Draft Order Converted`, plus the **`Create Draft Order Payment Link`** action.
- **`Umbraco.AI`:** Copilot tools `GetDraftOrderTool` and `SearchDraftOrdersTool`.

## Related Guides

- [Orders Overview](orders-overview.md) · [Manual Orders](manual-orders.md) · [Payment Links](../payments/payment-links.md) · [Customer Statements](statements.md)
