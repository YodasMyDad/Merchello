---
description: Create draft, phone, and B2B backoffice orders, set payment due dates, record timeline notes, and batch mark invoices paid.
---

# Manual / Backoffice Orders

Create phone, B2B, or sales-assisted orders directly from the backoffice via `IInvoiceService.CreateManualOrderAsync()` (`POST /umbraco/api/v1/orders/manual`).

## Checkout vs Manual Orders

| Aspect | Checkout Order | Manual Order |
| --- | --- | --- |
| `BasketId` | Checkout basket GUID | `null` |
| `Source.Type` | `"web"` | `"draft"` (`Constants.InvoiceSources.Draft`; `"manual"` is a legacy alias) |
| `Channel` | `"Online Store"` | `"Manual order"` (`Constants.InvoiceChannels.ManualOrder`) |
| Payment | Collected at checkout | Recorded later (manual payment, batch mark-paid, or payment link) |
| Customer | Auto-created from billing email | Picked via customer lookup (`GET /orders/customer-lookup`) or auto-created from billing email |

## Creating a Manual Order

`OrdersApiController.CreateManualOrder` validates [`CreateManualOrderDto`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Dtos/CreateManualOrderDto.cs) (requiring billing `name`, `email`, `addressOne`, `townCity`, `postalCode`, `countryCode`) and calls `IInvoiceService.CreateManualOrderAsync()`:

```http
POST /umbraco/api/v1/orders/manual
Content-Type: application/json

{
  "billingAddress": {
    "name": "Jane Doe",
    "email": "jane@example.com",
    "addressOne": "10 High Street",
    "townCity": "London",
    "postalCode": "SW1A 1AA",
    "countryCode": "GB"
  },
  "shippingAddress": null,
  "customItems": [
    {
      "name": "Consultancy — design review",
      "sku": "CONS-001",
      "price": 450.00,
      "cost": 150.00,
      "quantity": 1,
      "taxGroupId": "00000000-0000-0000-0000-000000000000",
      "isPhysicalProduct": false
    }
  ]
}
```

What `CreateManualOrderAsync()` does:

1. Calls `ICustomerService.GetOrCreateByEmailAsync()` from the billing address email (uses billing address as shipping address when `shippingAddress` is `null`).
2. Creates the draft invoice in store currency via `InvoiceFactory.CreateManual()` with `Source.Type = "draft"`, `Channel = "Manual order"`, and an initial timeline note.
3. If `customItems` are supplied, creates an initial order (`shippingCost: 0`) and calculates initial subtotal and tax from each item's `TaxGroup.TaxPercentage` (custom items without `taxGroupId` are non-taxable). If `customItems` is empty, `invoice.Orders` starts empty until items are added via the edit flow.
4. Returns `OperationResult<CreateManualOrderResultDto>` with the new `InvoiceId` and `InvoiceNumber`.

!!! warning "Factories and tax groups"
    Add catalog products, discounts, shipping costs, and full tax recalculation through the [invoice edit flow](invoice-editing.md), which delegates entity creation to [`InvoiceFactory`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Factories/InvoiceFactory.cs) and [`LineItemFactory`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Factories/LineItemFactory.cs)—never instantiate `new LineItem {}` directly (see [Factories](../advanced/factories.md)). Set `TaxGroupId` on custom items so tax providers can tax them; omitting it marks the item non-taxable.

## Draft Workflow and Source Tracking

1. **Create:** `POST /umbraco/api/v1/orders/manual` creates the unpaid draft invoice.
2. **Edit:** add catalog products, adjust shipping, apply discounts, and recalculate authoritative tax via [Invoice Editing](invoice-editing.md).
3. **Set due date (optional):** for account customers (`HasAccountTerms = true`), `InvoiceFactory.CreateManual()` supports optional `hasAccountTerms`/`paymentTermsDays` parameters; on invoices created via `CreateManualOrderAsync()`, set `DueDate` via `IInvoiceService.SetDueDateAsync(invoiceId, dueDate)` to drive [Customer Statements](statements.md) and [Invoice Reminders](../payments/payment-links.md#invoice-reminders).
4. **Collect payment:** mark paid manually ([Payment System Overview](../payments/payment-system-overview.md)), send a [Payment Link](../payments/payment-links.md), or batch-mark paid.

For programmatic integrations (API, POS, UCP), set `Invoice.Source` using `Constants.InvoiceSources` (`Draft`, `Ucp`, `Api`, `Pos`, `Mobile`, `Import`, `Other`) so revenue-by-channel reporting stays accurate. See [Invoice Source Tracking](orders-overview.md#invoice-source-tracking).

```csharp
invoice.Source = new InvoiceSource
{
    Type = Constants.InvoiceSources.Pos,
    DisplayName = "Point of Sale",
    SourceName = "Terminal A",
    SourceId = terminalId,
    SessionId = posSessionId
};
```

## Batch Mark-as-Paid

For B2B account customers settling multiple invoices in one bank transfer, [`OrdersApiController.BatchMarkAsPaid`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/OrdersApiController.cs) delegates to `IPaymentService.BatchMarkAsPaidAsync()`:

```http
POST /umbraco/api/v1/orders/batch-mark-paid
Content-Type: application/json

{
  "invoiceIds": ["<guid-1>", "<guid-2>"],
  "paymentMethod": "Bank Transfer",
  "reference": "BACS-20260315",
  "dateReceived": "2026-03-15T00:00:00Z"
}
```

`invoiceIds` and `paymentMethod` are required; `reference` and `dateReceived` are optional. Each invoice receives a payment for its remaining balance calculated by `IPaymentService.CalculatePaymentStatus()`.

## Invoice Notes

Record internal or customer-visible timeline notes via `IInvoiceService.AddNoteAsync()` (or `POST /umbraco/api/v1/orders/{invoiceId}/notes`) rather than mutating `invoice.Notes`:

```csharp
await invoiceService.AddNoteAsync(new AddInvoiceNoteParameters
{
    InvoiceId = invoiceId,
    Text = "Phone order — applied 10% loyalty discount.",
    VisibleToCustomer = false,
    AuthorName = currentUser.Name
}, ct);
```
