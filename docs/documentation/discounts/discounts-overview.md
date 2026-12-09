---
description: Configure and evaluate code-based and automatic discounts in Merchello across product discounts, order discounts, Buy-X-Get-Y, and free shipping with segment targeting and stacking rules.
---

# Discount Engine

Merchello supports code-based and automatic discounts across four categories: product discounts, order discounts, Buy-X-Get-Y (BOGO), and free shipping. Rules are configured in the backoffice and evaluated server-side whenever a basket changes. For C# basket integration (`ICheckoutDiscountService`), see [Checkout Discounts](../checkout/checkout-discounts.md).

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/discounts</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Discounts Engine](../assets/screenshots/backoffice-discounts.png){ loading=lazy }

<figcaption><strong>Discount Engine:</strong> Manage automatic and code-based promotions with live status tabs, segment targeting, stacking priorities, and usage counters.</figcaption>
</figure>

## Categories, Methods, and Value Types

| Enum | Values | Source |
| --- | --- | --- |
| `DiscountCategory` | `AmountOffProducts`, `AmountOffOrder`, `BuyXGetY`, `FreeShipping` | [`DiscountCategory.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Models/DiscountCategory.cs) |
| `DiscountMethod` | `Code` (shopper enters at checkout), `Automatic` (evaluated automatically) | [`DiscountMethod.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Models/DiscountMethod.cs) |
| `DiscountValueType` | `FixedAmount`, `Percentage`, `Free` (100% off, used by `BuyXGetY`) | [`DiscountValueType.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Models/DiscountValueType.cs) |
| `DiscountRequirementType` | `None`, `MinimumPurchaseAmount`, `MinimumQuantity` | [`DiscountRequirementType.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Models/DiscountRequirementType.cs) |

!!! note "Tax-aware math (`ApplyAfterTax`)"
    Setting `ApplyAfterTax = true` on a discount calculates the saving against the tax-inclusive total and reverse-calculates the pre-tax discount amount (e.g., 10% off £120 inc. tax = £12 saved). The default is `false` (applied to the pre-tax subtotal).

### Category Rules & Stacking

- **`AmountOffProducts`:** applied line by line to matching items via `DiscountTargetRule` (`IsExclusion` supported). Valid [`DiscountTargetType`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Models/DiscountTargetType.cs) values: `AllProducts`, `SpecificProducts` (matches `ProductId` or `ProductRootId`), `Collections`, `ProductFilters`, `ProductTypes`, `Suppliers`, and `Warehouses`.
- **`AmountOffOrder`:** applied to the running order subtotal (fixed amount or percentage).
- **`BuyXGetY`:** evaluated by [`IBuyXGetYCalculator`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Services/Interfaces/IBuyXGetYCalculator.cs) using `DiscountBuyXGetYConfig`: trigger (`BuyXTriggerType`: `MinimumQuantity` or `MinimumPurchaseAmount`), buy/get target rules (`DiscountTargetType` + target GUIDs), reward value (`DiscountValueType`), selection (`BuyXGetYSelectionMethod`: `Cheapest` or `MostExpensive`), and `PerOrderUsageLimit`.
- **`FreeShipping`:** uses `DiscountFreeShippingConfig` (`FreeShippingCountryScope`: `AllCountries`, `SelectedCountries`, `ExcludedCountries`; optional `ExcludeRatesOverAmount`/`ExcludeRatesOverValue`; optional `AllowedShippingOptionIds`). When a basket has multiple shipping groups, **every** entry in `DiscountContext.SelectedShippingOptionIds` must be allowed; partial matches do not qualify.
- **Priority & stacking:** combinable discounts sort by `Priority` (lower runs first, default `1000`) and apply sequentially against a running subtotal. Two discounts stack only when **both** allow combining with each other's category (`CanCombineWithProductDiscounts`, `CanCombineWithOrderDiscounts`, `CanCombineWithShippingDiscounts`).
- **Composable Rule Trees (`ALL` / `ANY` / `FUNNEL`):** Combine arbitrarily nested conditions using 5 built-in `IDiscountRuleProvider`s (`country`, `order-property`, `line-item-property`, `payment-method`, `shipping-method`) or register custom C# rule providers via `ExtensionManager` (see [Discount Rules &amp; External Product Adapters](../extending/discount-rules-and-adapters.md)).
- **Bulk Coupon Code Pools &amp; Tiered Volume Discounts:** Generate thousands of single-use campaign codes (`DiscountCouponCode`) under one promotion with CSV export, configure multi-bracket volume/spend tiers (`DiscountTierConfig`), and hook custom surcharges or rebates via `IPriceAdjuster` / `IAmountAdjuster`.

## Applying & Removing Discount Codes via API

Endpoints live on [`CheckoutApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutApiController.cs):

| Method | Route | Behavior & Status Codes |
| --- | --- | --- |
| `POST` | `/api/merchello/checkout/discount/apply` | Validates and applies `{ "code": "SAVE10" }` and refreshes automatic discounts. Returns `200`, `400` (invalid/unmet rule), or **`429 Too Many Requests`** (rate-limited at **5 attempts/min per basket**). |
| `DELETE` | `/api/merchello/checkout/discount/{discountId}` | Removes a promotional discount by `discountId` and refreshes automatic discounts. |

Both endpoints return `ApplyDiscountResponseDto`:

```json
{
    "success": true,
    "message": "Discount applied successfully.",
    "basket": { "...": "..." },
    "discountDelta": 5.00,
    "warnings": []
}
```

On `400` or `429`, `success` is `false` and `message` explains why (expired, minimum requirement not met, usage limit reached, customer ineligible, or too many attempts). `discountDelta` reports the absolute change in `displayDiscount` (display currency).

### Storefront JavaScript Example

```javascript
async function applyDiscountCode(code) {
    const response = await fetch('/api/merchello/checkout/discount/apply', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ code })
    });
    const result = await response.json();

    if (response.status === 429) {
        // Rate limit exceeded (5 attempts/min per basket)
        return { error: result.message };
    }
    if (!response.ok || !result.success) {
        return { error: result.message };
    }
    // result.basket has updated totals; result.discountDelta has display-currency delta
    return { basket: result.basket, delta: result.discountDelta };
}

async function removeDiscount(discountId) {
    const response = await fetch(`/api/merchello/checkout/discount/${discountId}`, {
        method: 'DELETE'
    });
    return response.json();
}
```

## Automatic Discounts & Checkout Lifecycle

Automatic discounts require no storefront API call. `ICheckoutDiscountService` and `IDiscountEngine` re-evaluate them automatically on every basket-affecting action:

1. **Basket changes** (add/remove/quantity): evaluates automatic discounts and applies any active [Google Auto Discount](../advanced/google-auto-discount.md).
2. **Addresses saved:** refreshes location-dependent discounts.
3. **Shipping selected:** refreshes shipping-dependent discounts (e.g., `FreeShipping`).
4. **Code applied/removed:** validates the code and refreshes automatic discounts.
5. **Invoice creation:** freezes discounts as negative-amount line items on the invoice and records usage atomically via `IDiscountService.TryRecordUsageAsync()` (enforcing `TotalUsageLimit` and `PerCustomerUsageLimit`).

If a basket change invalidates an applied discount (for example, dropping below `MinimumPurchaseAmount`), it is removed automatically with a warning message. `DiscountStatusJob` transitions scheduled discounts (`Scheduled` → `Active` → `Expired`).

## Basket & Confirmation Display

Discounts are stored on the basket as negative-amount line items and surfaced on `CheckoutBasketDto` (with matching fields on `OrderConfirmationDto`):

```json
{
    "subTotal": 120.00,
    "discount": 12.00,
    "tax": 21.60,
    "shipping": 5.99,
    "total": 135.59,
    "formattedDiscount": "$12.00",
    "formattedDisplayDiscount": "$12.00",
    "appliedDiscounts": [
        {
            "id": "3fa85f64-5717-4562-b3fc-2c963f66afa6",
            "name": "Summer Sale",
            "code": null,
            "amount": 12.00,
            "formattedAmount": "$12.00",
            "isAutomatic": true
        }
    ]
}
```

| Field | Use Case |
| --- | --- |
| `discount` / `formattedDiscount` | Store-currency total (calculations/reporting) |
| `displayDiscount` / `formattedDisplayDiscount` | Customer display currency (tax-exclusive) |
| `taxInclusiveDisplayDiscount` / `formattedTaxInclusiveDisplayDiscount` | Customer display currency when `DisplayPricesIncTax` is enabled |
| `appliedDiscounts` | Individual discount rows (`code` is `null` and `isAutomatic: true` for automatic discounts) |

## Segment Targeting

Each rule in `Discount.EligibilityRules` uses [`DiscountEligibilityType`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Models/DiscountEligibilityType.cs):

- `AllCustomers`: no restriction
- `CustomerSegments`: members of specified [customer segments](../customers/customer-segments.md) (manual or automated), evaluated internally via `ICustomerSegmentService.IsCustomerInSegmentAsync()`
- `SpecificCustomers`: explicit customer ID allow-list

## Multi-Currency Invariants

Basket amounts (including discounts) stay in **store currency** regardless of display currency. Display fields calculate on the fly (`amount * rate`); invoice creation converts to presentment currency (`amount / rate`), locks the exchange rate, and stores `DiscountInStoreCurrency` for reporting. Always render DTO-provided display fields rather than hand-converting. See [Multi-Currency Overview](../multi-currency/multi-currency-overview.md).

## Related Topics

- [Checkout Discounts](../checkout/checkout-discounts.md): `ICheckoutDiscountService` usage and lifecycle
- [Customer Segments](../customers/customer-segments.md): segment-gated eligibility
- [Multi-Currency Overview](../multi-currency/multi-currency-overview.md): exchange-rate invariants
- [Services & APIs Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/services-and-apis.md): internal discount service catalog
