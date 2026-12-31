---
description: Create draft, phone, and B2B backoffice orders, set payment due dates, record timeline notes, and batch mark invoices paid.
---

# Manual / Backoffice Orders

Create phone, B2B, or sales-assisted invoices directly from the backoffice via `IInvoiceService.CreateManualOrderAsync()` (`POST /umbraco/api/v1/orders/manual`).

!!! tip "Need a pre-invoice quote, Quote PDF, or hosted payment link first?"
    Use **[Draft Orders & B2B Quotes](draft-orders-and-quotes.md)** (**Merchello → Sales → Orders → Draft Orders**) when a customer still needs to review or pay a quote before it enters your financial ledger. Use **Manual Orders** (**Merchello → Sales → Orders → Create order**) when you want to create a live unpaid `Invoice` immediately.

| Aspect | Checkout Order | Manual Order |
|--------|----------------|--------------|
| `BasketId` | Checkout basket GUID | `null` |
| `Source.Type` / `Channel` | `"web"` / `"Online Store"` | `"draft"` (`Constants.InvoiceSources.Draft`; legacy `"manual"`) / `"Manual order"` (`Constants.InvoiceChannels.ManualOrder`) |
| Payment | Collected at checkout | Recorded later (manual payment, batch mark-paid, or payment link) |
| Customer | Auto-created from billing email | Customer lookup (`GET /orders/customer-lookup`) or auto-created from billing email |

## Creating a Manual Order

`OrdersApiController.CreateManualOrder` validates [`CreateManualOrderDto`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Dtos/CreateManualOrderDto.cs) (requiring billing `name`, `email`, `addressOne`, `townCity`, `postalCode`, `countryCode`):

```http
POST /umbraco/api/v1/orders/manual
Content-Type: application/json

{
  "billingAddress": { "name": "Jane Doe", "email": "jane@example.com", "addressOne": "10 High Street", "townCity": "London", "postalCode": "SW1A 1AA", "countryCode": "GB" },
  "shippingAddress": null,
  "customItems": [{ "name": "Consultancy - design review", "sku": "CONS-001", "price": 450.00, "cost": 150.00, "quantity": 1, "taxGroupId": "00000000-0000-0000-0000-000000000000", "isPhysicalProduct": false }]
}
```

`CreateManualOrderAsync()`: (1) calls `ICustomerService.GetOrCreateByEmailAsync()` (copies billing to shipping when `null`), (2) creates the draft invoice in store currency via `InvoiceFactory.CreateManual()` (`Source.Type = "draft"`, `Channel = "Manual order"`, initial timeline note), (3) if `customItems` are supplied, creates one order for every combination of `warehouseId` and `shippingOptionId` in the items, with the normal charge of that shipping option, and calculates tax for the shipping address (omitting `taxGroupId` marks items non-taxable; empty `customItems` leaves `invoice.Orders` empty until edited). A `warehouseId` without a `shippingOptionId` means no delivery. Physical items without a warehouse go in an order from the default warehouse with a shipping cost of 0. Items that are not physical go with the first order. A shipping option of another warehouse is refused, and (4) returns `OperationResult<CreateManualOrderResultDto>` (`InvoiceId`, `InvoiceNumber`).

!!! warning "Factories & tax groups"
    Add catalog products, discounts, shipping, and authoritative tax through [Invoice Editing](invoice-editing.md), which uses [`InvoiceFactory`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Factories/InvoiceFactory.cs) and [`LineItemFactory`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Factories/LineItemFactory.cs). Never instantiate `new LineItem {}` directly ([Factories](../advanced/factories.md)).

## Workflow, Due Dates & Source Tracking

1. **Create:** `POST /umbraco/api/v1/orders/manual` creates the unpaid draft invoice.
2. **Edit:** Add catalog items, shipping, discounts, and tax via [Invoice Editing](invoice-editing.md).
3. **Set due date:** `InvoiceFactory.CreateManual()` accepts optional `hasAccountTerms`/`paymentTermsDays`; on manual orders, set `DueDate` via `IInvoiceService.SetDueDateAsync(invoiceId, dueDate)` to drive [Customer Statements](statements.md) and [Invoice Reminders](../payments/payment-links.md#invoice-reminders).
4. **Collect payment:** Mark paid manually ([Payment System Overview](../payments/payment-system-overview.md)), send a [Payment Link](../payments/payment-links.md), or batch-mark paid.
5. **Source tracking:** For API/POS/UCP orders, set `invoice.Source` using `Constants.InvoiceSources` (`Draft`, `Ucp`, `Api`, `Pos`, `Mobile`, `Import`, `Other`) with `DisplayName`, `SourceName`, `SourceId`, and `SessionId` ([Invoice Source Tracking](orders-overview.md#invoice-source-tracking)).

## Batch Mark-as-Paid & Invoice Notes

Settle multiple B2B invoices in one bank transfer via `POST /umbraco/api/v1/orders/batch-mark-paid` (`IPaymentService.BatchMarkAsPaidAsync()`):

```json
{
  "invoiceIds": ["<guid-1>", "<guid-2>"],
  "paymentMethod": "Bank Transfer",
  "reference": "BACS-20260315",
  "dateReceived": "2026-03-15T00:00:00Z"
}
```

`invoiceIds` and `paymentMethod` are required (`reference`, `dateReceived` optional). `dateReceived` is in UTC, and a time that lies ahead counts as now. Each invoice receives a payment for its remaining balance from `IPaymentService.CalculatePaymentStatus()`.

Record timeline notes via `IInvoiceService.AddNoteAsync()` or `POST /umbraco/api/v1/orders/{invoiceId}/notes` (never mutate `invoice.Notes`):

```csharp
await invoiceService.AddNoteAsync(new AddInvoiceNoteParameters
{
    InvoiceId = invoiceId, Text = "Phone order: applied 10% loyalty discount.",
    VisibleToCustomer = false, AuthorName = currentUser.Name
}, ct);
```
