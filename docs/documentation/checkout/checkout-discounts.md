# Checkout Discounts

[`ICheckoutDiscountService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutDiscountService.cs) bridges the [Discount Engine](../discounts/discounts-overview.md) and in-flight baskets.

!!! warning "Invariant"
    Never compute discounts in controllers, views, or JS. Discounts are stored as `LineItemType.Discount` line items with negative `Amount` values, and `Basket.Discount` is produced by `ICheckoutService.CalculateBasketAsync()`.

## Discount Types

| Type | Trigger | Behaviour |
|------|---------|-----------|
| **Discount codes** | Customer submits code | Validated against rules, rate-limited (**5 attempts/min per basket**), revalidated on basket changes |
| **Automatic discounts** | Basket meets rules | Refreshed automatically on every basket change |
| **Google auto-discounts** | Google Shopping promotion cookie | Linked to a specific product SKU on add-to-basket (replaces any prior Google auto-discount on that SKU) |

## API Endpoints

- **`POST /api/merchello/checkout/discount/apply`** — `{ "code": "SAVE10" }` → `200 OK` `{ "success": true, "message": "Discount applied successfully.", "basket": { ... }, "discountDelta": 5.00 }` or `400` `{ "success": false, "message": "..." }`. `discountDelta` is the absolute display-currency discount change (`>= 0`).
- **`DELETE /api/merchello/checkout/discount/{discountId:guid}`** — removes a promotional discount by `discountId` and returns `ApplyDiscountResponseDto` (`basket`, `discountDelta`).

## Service Usage

```csharp
// Apply code (publishes cancelable DiscountCodeApplyingNotification + DiscountCodeAppliedNotification)
var apply = await checkoutDiscountService.ApplyDiscountCodeAsync(
    basket, "SAVE10", countryCode: basket.ShippingAddress?.CountryCode, ct);

// Remove by promotional DiscountId or discount LineItem.Id
await checkoutDiscountService.RemovePromotionalDiscountAsync(basket, discountId, null, ct);
await checkoutDiscountService.RemoveDiscountFromBasketAsync(basket, discountLineItemId, null, ct);

// Revalidate code + automatic discounts & combination rules (called automatically by CheckoutService)
var refreshed = await checkoutDiscountService.RefreshPromotionalDiscountsAsync(basket, null, ct);
var updated   = await checkoutDiscountService.RefreshAutomaticDiscountsAsync(basket, null, ct); // compatibility wrapper

// Preview applicable automatic discounts without mutating basket
var applicable = await checkoutDiscountService.GetApplicableAutomaticDiscountsAsync(basket, ct);
// Each ApplicableDiscount: item.Discount (Discount entity), item.CalculatedAmount, item.CanCombine
```

### Google Auto-Discounts & Custom Line Items

`StorefrontApiController.AddToBasket` calls `ApplyGoogleAutoDiscountAsync` automatically when middleware populates `HttpContext.Items["MerchelloGoogleAutoDiscount"]` (with unexpired `CheckoutExpiryUtc` and `OfferId` matching `ProductId`). See [Google Auto Discount](../advanced/google-auto-discount.md).

```csharp
// Manual Google auto-discount
await checkoutDiscountService.ApplyGoogleAutoDiscountAsync(new ApplyGoogleAutoDiscountParameters
{
    Basket = basket, LinkedSku = "TSHIRT-RED-L", DiscountPercentage = 15,
    DiscountCode = "GOOGLE15", OfferId = "product-guid", CountryCode = basket.ShippingAddress?.CountryCode
}, ct);

// Custom discount line item (Amount is positive; stored as negative on the line item)
await checkoutDiscountService.AddDiscountToBasketAsync(new AddDiscountToBasketParameters
{
    Basket = basket, Amount = 10.00m, DiscountValueType = DiscountValueType.FixedAmount,
    LinkedSku = null, Name = "VIP Credit", Reason = "Manual adjustment",
    CountryCode = basket.ShippingAddress?.CountryCode
}, ct);
```

## Checkout Lifecycle

1. **Add to basket** — applies active Google auto-discount (if matching) and evaluates automatic discounts.
2. **Save addresses / shipping** — `RefreshPromotionalDiscountsAsync` re-evaluates location-, warehouse-, and shipping-dependent discounts.
3. **Apply/remove code** — validates code (5/min/basket), applies, and runs full combination/priority refresh.
4. **Order creation** — discount line items copy to invoice/orders (product-linked discounts follow their parent SKU).

If a basket change invalidates an applied discount (e.g., minimum threshold or combination conflict), it is removed automatically with a warning message.
