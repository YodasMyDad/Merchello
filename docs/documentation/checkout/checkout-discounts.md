---
description: Apply and remove promo codes, refresh automatic discounts, and integrate Google Auto Discounts during checkout via ICheckoutDiscountService and the Checkout API.
---

# Checkout Discounts

[`ICheckoutDiscountService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutDiscountService.cs) bridges the [Discount Engine](../discounts/discounts-overview.md) and in-flight baskets during checkout.

!!! warning "Single source of truth invariant"
    Never compute discount amounts in controllers, views, or JS. Discounts are persisted on the basket as `LineItemType.Discount` line items with negative `Amount` values, and `Basket.Discount` is calculated exclusively by `ICheckoutService.CalculateBasketAsync()`.

## Discount Types

| Type | Trigger | Behaviour |
|------|---------|-----------|
| **Discount codes** | Shopper enters code | Validated against rules, rate-limited (**5 attempts/min per basket**), revalidated automatically on basket changes |
| **Automatic discounts** | Basket meets rules | Re-evaluated automatically whenever the basket, address, or shipping changes |
| **Google auto-discounts** | Google Shopping promotion cookie | Linked to a specific product SKU on add-to-basket (replaces any prior Google auto-discount on that SKU) |

## API Endpoints

- **`POST /api/merchello/checkout/discount/apply`**
  - Request: `{ "code": "SAVE10" }`
  - **`200 OK`:** `ApplyDiscountResponseDto` — `{ "success": true, "message": "Discount applied successfully.", "basket": { ... }, "discountDelta": 5.00, "warnings": [] }`. `discountDelta` is the absolute change in `displayDiscount` (display currency, `>= 0`).
  - **`400 Bad Request`:** `{ "success": false, "message": "..." }` (invalid/expired code, minimum purchase not met, usage limit reached, or customer ineligible).
  - **`429 Too Many Requests`:** `{ "success": false, "message": "Too many discount code attempts..." }` when the **5 attempts/minute per basket** rate limit is exceeded.
- **`DELETE /api/merchello/checkout/discount/{discountId:guid}`**
  - Removes a promotional discount by `discountId`, refreshes automatic discounts, and returns `ApplyDiscountResponseDto` (`basket`, `discountDelta`, `warnings`).

## Service Usage (`ICheckoutDiscountService`)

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

// Preview applicable automatic discounts without mutating the basket
var applicable = await checkoutDiscountService.GetApplicableAutomaticDiscountsAsync(basket, ct);
// Each ApplicableDiscount: item.Discount (Discount entity), item.CalculatedAmount, item.CanCombine
```

### Google Auto-Discounts & Custom Line Items

`StorefrontApiController.AddToBasket` calls `ApplyGoogleAutoDiscountAsync` automatically when middleware populates `HttpContext.Items["MerchelloGoogleAutoDiscount"]` (with unexpired `CheckoutExpiryUtc` and `OfferId` matching `ProductId`). See [Google Auto Discount](../advanced/google-auto-discount.md).

```csharp
// Manual Google auto-discount
await checkoutDiscountService.ApplyGoogleAutoDiscountAsync(new ApplyGoogleAutoDiscountParameters
{
    Basket = basket,
    LinkedSku = "TSHIRT-RED-L",
    DiscountPercentage = 15,
    DiscountCode = "GOOGLE15",
    OfferId = "product-guid",
    CountryCode = basket.ShippingAddress?.CountryCode
}, ct);

// Custom discount line item (Amount is positive; stored as negative on the line item)
await checkoutDiscountService.AddDiscountToBasketAsync(new AddDiscountToBasketParameters
{
    Basket = basket,
    Amount = 10.00m,
    DiscountValueType = DiscountValueType.FixedAmount,
    LinkedSku = null,
    Name = "VIP Credit",
    Reason = "Manual adjustment",
    CountryCode = basket.ShippingAddress?.CountryCode
}, ct);
```

## Checkout Lifecycle

1. **Add to basket** — applies any active Google auto-discount and evaluates automatic discounts.
2. **Save addresses / shipping** — `RefreshPromotionalDiscountsAsync` re-evaluates location-, warehouse-, and shipping-dependent discounts (such as `FreeShipping`).
3. **Apply/remove code** — validates code (rate-limited at **5/min/basket**), applies it, and runs full combination and priority evaluation.
4. **Order creation** — discount line items copy onto the invoice/orders (product-linked discounts follow their parent SKU) and usage counts are recorded atomically.

If a basket change invalidates an applied discount (for example, dropping below `MinimumPurchaseAmount` or hitting a stacking conflict), Merchello removes it automatically and includes a warning message.

## Next Steps

- [Discount Engine](../discounts/discounts-overview.md) — discount categories, BOGO, stacking rules, and segment eligibility
- [Checkout Flow Overview](./checkout-flow.md) — how discounts fit into the checkout lifecycle
- [Google Auto Discount](../advanced/google-auto-discount.md) — Google Shopping automated promotions
