---
description: Edit unpaid Merchello invoices. Adjust quantities, add products or custom items, apply discounts, override shipping, and recalculate tax.
---

# Invoice Editing

[`IInvoiceEditService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Services/Interfaces/IInvoiceEditService.cs) modifies existing invoices (adjusting quantities, adding/removing products or custom items, applying discounts, overriding shipping, or exempting tax) while recalculating totals through the same calculation services used at checkout.

!!! note "Scope and editability"
    - Invoice editing recalculates totals; it does **not** issue refunds. If an edit reduces the total below the paid amount, issue a [refund](../payments/refunds.md) (`IPaymentService.CalculatePaymentStatus()` remains the payment-status source of truth).
    - Invoices with any `PartiallyShipped` or `Shipped` order (or where all orders are `Shipped`/`Completed`) cannot be edited; `GetInvoiceForEditAsync()` reports `CanEdit = false` with `CannotEditReason`.

## Service Methods and Admin Endpoints

`IInvoiceEditService` exposes four methods, wired via `OrdersApiController` under `/umbraco/api/v1`:

| Service Method | Admin API Endpoint | Purpose |
| --- | --- | --- |
| `GetInvoiceForEditAsync(invoiceId, ct)` | `GET /orders/{invoiceId}/edit` | Loads editing context, editability check, and per-item stock availability. |
| `PreviewInvoiceEditAsync(invoiceId, request, ct)` | `POST /orders/{invoiceId}/preview-edit` | Recalculates totals without persisting (single source of truth for UI previews). |
| `PreviewDiscountAsync(request, ct)` | `POST /orders/preview-discount` | Calculates a single line-item discount preview without persisting. |
| `EditInvoiceAsync(parameters, ct)` | `PUT /orders/{invoiceId}/edit` | Validates, applies stock/line changes, recalculates totals, and persists (`OperationResult<EditInvoiceResultDto>`). |

Always preview edits via `PreviewInvoiceEditAsync()` before calling `EditInvoiceAsync()`. `PreviewEditResultDto` returns invoice-currency totals (`SubTotal`, `DiscountTotal`, `AdjustedSubTotal`, `ShippingTotal`, `Tax`, `Total`), store-currency metadata (`CurrencyCode`, `CurrencySymbol`, `StoreCurrencyCode`, `StoreCurrencySymbol`, `PricingExchangeRate`, `TotalInStoreCurrency`), per-line breakdowns (`LineItems`), and validation `Warnings`.

## `EditInvoiceDto` Contract

A single `EditInvoiceDto` request combines any subset of operations:

```csharp
public class EditInvoiceDto
{
    public List<EditLineItemDto> LineItems { get; set; } = [];              // qty / line discount changes
    public List<RemoveLineItemDto> RemovedLineItems { get; set; } = [];     // { Id, ShouldReturnToStock = true }
    public List<Guid> RemovedOrderDiscounts { get; set; } = [];             // discount line IDs to remove
    public List<AddCustomItemDto> CustomItems { get; set; } = [];           // non-catalog items (Name, Sku, Price, Cost, Quantity, TaxGroupId, IsPhysicalProduct, WarehouseId, ShippingOptionId, Addons)
    public List<AddProductToOrderDto> ProductsToAdd { get; set; } = [];     // catalog variants + add-ons
    public List<LineItemDiscountDto> OrderDiscounts { get; set; } = [];     // manual order-level discounts
    public List<string> OrderDiscountCodes { get; set; } = [];              // promo codes evaluated via discount rules
    public List<OrderShippingUpdateDto> OrderShippingUpdates { get; set; } = []; // { OrderId, ShippingCost }
    public string? EditReason { get; set; }                                 // logged to invoice timeline notes
    public bool ShouldRemoveTax { get; set; }                               // VAT/tax exemption across all lines
}
```

Key nested DTOs:

```csharp
public class EditLineItemDto
{
    public Guid Id { get; set; }
    public int? Quantity { get; set; }                      // null = unchanged
    public bool ShouldReturnToStock { get; set; } = true;   // false for damaged/faulty returns
    public LineItemDiscountDto? Discount { get; set; }
}

public class AddProductToOrderDto
{
    public Guid ProductId { get; set; }
    public int Quantity { get; set; } = 1;
    public Guid WarehouseId { get; set; }
    public Guid ShippingOptionId { get; set; }
    public string? SelectionKey { get; set; }               // "so:{guid}" or "dyn:{provider}:{serviceCode}" (overrides ShippingOptionId)
    public List<OrderAddonDto> Addons { get; set; } = [];
}

public class LineItemDiscountDto
{
    public string? DisplayName { get; set; }
    public DiscountValueType Type { get; set; }             // FixedAmount, Percentage, or Free
    public decimal Value { get; set; }
    public string? Reason { get; set; }
    public bool IsVisibleToCustomer { get; set; }
}
```

## Recalculation Pipeline and Stock Tracking

On preview and save, `InvoiceEditService` coordinates the shared domain services:

1. **Order grouping (`IOrderGroupingStrategyResolver`):** builds a virtual basket for newly added products to assign warehouse/shipping groups.
2. **Shipping (`IShippingService`, `IShippingProviderManager`):** resolves shipping options and applies any `OrderShippingUpdates`.
3. **Discounts (`IDiscountEngine`, `IDiscountService`):** evaluates promotional `OrderDiscountCodes` and manual line/order discounts.
4. **Tax (`ITaxOrchestrationService`, `ITaxService`, `ITaxProviderManager`):** preserves `ProductRoot.TaxGroupId`, resolves product/shipping tax configuration, and calls external tax providers with `AllowEstimate = false` (fails closed if an external provider is unavailable).
5. **Totals (`ILineItemService`, `ICurrencyService`):** recalculates `SubTotal`, `Discount`, `AdjustedSubTotal`, `Tax`, and `Total`.

**Stock tracking (`IInventoryService`):**
- **Increasing quantity / adding products:** checks `GetAvailableStockAsync()` for tracked items and reserves additional units.
- **Decreasing quantity / removing items:** releases reserved stock unless `ShouldReturnToStock = false` (damaged/faulty).

## Multi-Currency Invariant

Exchange rates locked at invoice creation (`PricingExchangeRate`, `PricingExchangeRateSource`, `PricingExchangeRateTimestampUtc`) are **never refetched** during edits. All recalculated totals and `*InStoreCurrency` reporting fields use the invoice's original locked rate. See [Multi-Currency Overview](../multi-currency/multi-currency-overview.md).

## Related

- [Orders Overview](orders-overview.md): invoice/order model and statuses
- [Payment System Overview](../payments/payment-system-overview.md) and [Refunds](../payments/refunds.md)
- [Checkout Flow](../checkout/checkout-flow.md): shared calculation pipeline
