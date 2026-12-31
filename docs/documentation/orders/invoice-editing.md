---
description: Edit unpaid Merchello invoices. Adjust quantities, add products or custom items, apply discounts, override shipping, and recalculate tax.
---

# Invoice Editing

[`IInvoiceEditService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Services/Interfaces/IInvoiceEditService.cs) modifies existing invoices (quantities, products, custom items, discounts, shipping overrides, or tax exemptions) using the same calculation services as checkout.

!!! note "Scope & editability"
    - Editing recalculates totals; it does **not** issue refunds. If an edit reduces `Total` below the paid amount, issue a [refund](../payments/refunds.md) (`IPaymentService.CalculatePaymentStatus()` stays the source of truth).
    - **Partial-shipment editing:** Invoices containing `PartiallyShipped` orders can be edited for remaining unfulfilled items. Already-shipped units are locked (`ShippedQuantity`, `UnfulfilledQuantity`, `MinQuantity`, `CanRemove`, `CanEditDiscount` on `LineItemForEditDto` / `CanEdit` on `OrderForEditDto`): you cannot reduce a line item below its shipped quantity, remove shipped lines, or edit fully `Shipped`/`Completed` orders. If reducing/removing unfulfilled items leaves every remaining shippable unit fulfilled, the order status automatically reconciles from `PartiallyShipped` to `Shipped` or `Completed`.
    - Invoices where **all** orders are `Shipped`/`Completed`, cancelled, have active `Preparing` or `ReadyForPickup` shipments, or are multi-currency invoices missing a locked `PricingExchangeRate` cannot be edited (`GetInvoiceForEditAsync()` returns `CanEdit = false` and `CannotEditReason`).

## Service Methods & Admin Endpoints (`/umbraco/api/v1`)

| Service Method (`IInvoiceEditService`) | Admin API (`OrdersApiController`) | Purpose |
|----------------------------------------|-----------------------------------|---------|
| `GetInvoiceForEditAsync(invoiceId, ct)` | `GET /orders/{invoiceId}/edit` | Loads editing context, editability check, and per-item stock |
| `PreviewInvoiceEditAsync(invoiceId, request, ct)` | `POST /orders/{invoiceId}/preview-edit` | Recalculates totals without persisting (source of truth for UI previews) |
| `PreviewDiscountAsync(request, ct)` | `POST /orders/preview-discount` | Single line-item discount preview without persisting |
| `EditInvoiceAsync(parameters, ct)` | `PUT /orders/{invoiceId}/edit` | Validates, applies stock/line changes, recalculates, persists (`OperationResult<EditInvoiceResultDto>`) |

Always preview via `PreviewInvoiceEditAsync()` before saving. `PreviewEditResultDto` returns invoice-currency totals (`SubTotal`, `DiscountTotal`, `AdjustedSubTotal`, `ShippingTotal`, `Tax`, `Total`), currency/FX metadata (`CurrencyCode`, `CurrencySymbol`, `StoreCurrencyCode`, `StoreCurrencySymbol`, `PricingExchangeRate`, `TotalInStoreCurrency`), per-line breakdowns (`LineItems`), and `Warnings`.

## `EditInvoiceDto` Contract

```csharp
public class EditInvoiceDto
{
    public List<EditLineItemDto> LineItems { get; set; } = [];                   // { Id, Quantity?, ShouldReturnToStock = true, Discount? }
    public List<RemoveLineItemDto> RemovedLineItems { get; set; } = [];          // { Id, ShouldReturnToStock = true }
    public List<Guid> RemovedOrderDiscounts { get; set; } = [];                  // discount line IDs to remove
    public List<AddCustomItemDto> CustomItems { get; set; } = [];                // { Name, Sku, Price, Cost, Quantity, TaxGroupId, IsPhysicalProduct, WarehouseId, ShippingOptionId, Addons }
    public List<AddProductToOrderDto> ProductsToAdd { get; set; } = [];          // { ProductId, Quantity = 1, WarehouseId, ShippingOptionId, SelectionKey?, Addons }
    public List<LineItemDiscountDto> OrderDiscounts { get; set; } = [];          // { DisplayName?, Type (FixedAmount|Percentage|Free), Value, Reason?, IsVisibleToCustomer }
    public List<string> OrderDiscountCodes { get; set; } = [];                   // promo codes evaluated via discount rules
    public List<OrderShippingUpdateDto> OrderShippingUpdates { get; set; } = []; // { OrderId, ShippingCost }
    public string? EditReason { get; set; }                                      // logged to invoice timeline notes
    public bool ShouldRemoveTax { get; set; }                                    // VAT/tax exemption across all lines
}
```

On `AddProductToOrderDto`, `SelectionKey` (`"so:{guid}"` or `"dyn:{provider}:{serviceCode}"`) overrides `ShippingOptionId`. On `EditLineItemDto` / `RemoveLineItemDto`, set `ShouldReturnToStock = false` for damaged/faulty items.

## Recalculation Pipeline, Stock & FX Invariant

1. **Order grouping (`IOrderGroupingStrategyResolver`):** Virtual basket assigns warehouse/shipping groups for added products.
2. **Shipping (`IShippingService`, `IShippingProviderManager`):** Resolves options and applies `OrderShippingUpdates`.
3. **Discounts (`IDiscountEngine`, `IDiscountService`):** Works out the order's promotions again for the edited lines (see [Promotions](#promotions)). Evaluates new `OrderDiscountCodes` and manual line/order discounts. When an added or removed product changes whether the invoice counts with tax, a fixed order discount is converted so it is worth the same. The entered amount is kept, so undoing the edit gives the first total again.
4. **Tax (`ITaxOrchestrationService`, `ITaxService`, `ITaxProviderManager`):** Preserves `ProductRoot.TaxGroupId`, resolves product/shipping tax config, calls external tax providers with `AllowEstimate = false` (fails closed if unavailable) and the date of the invoice. Avalara then uses the rates and the tax period of the sale. Stripe Tax accepts a date of up to 30 days ago, so an older order is taxed at the rates of today. TaxJar has no date in its calculation and always uses the rates of today.
5. **Totals (`ILineItemService`, `ICurrencyService`):** Recalculates `SubTotal`, `Discount`, `AdjustedSubTotal`, `Tax`, and `Total`.
6. **Stock (`IInventoryService`):** Increases/additions verify `GetAvailableStockAsync()` and reserve units; decreases/removals release reserved stock unless `ShouldReturnToStock = false`.
7. **Locked FX invariant:** `PricingExchangeRate`, `PricingExchangeRateSource`, and `PricingExchangeRateTimestampUtc` are **never refetched** on edit; all `*InStoreCurrency` totals reuse the original locked rate ([Multi-Currency Overview](../multi-currency/multi-currency-overview.md)).

## Promotions

When you add, remove or change the quantity of a line, the order's promotions follow. A 10% code on an order that drops from 100 to 60 gives 6 instead of 10. The preview shows exactly what is saved.

- **Ended promotions still count.** The customer has already earned the promotion, so its end date, status and usage limit do not matter.
- **Minimums still count.** If the edited order no longer reaches the promotion's minimum spend or quantity, the promotion is removed. The preview warns you, and the timeline says so.
- **Changed or deleted promotions** keep the value the customer got, in proportion to the lines that are left.
- **Discounts you typed yourself** stay as you typed them.
- **Other edits**, such as an address or a note, do not touch promotions.

If the order was paid already and becomes cheaper, refund the difference.

## Related Guides

- [Orders Overview](orders-overview.md) · [Payment System Overview](../payments/payment-system-overview.md) · [Refunds](../payments/refunds.md) · [Checkout Flow](../checkout/checkout-flow.md)
