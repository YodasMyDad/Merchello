---
description: Configure and evaluate code-based and automatic discounts in Merchello across product discounts, order discounts, Buy-X-Get-Y, and free shipping with segment targeting and stacking rules.
---

# Discount Engine

Merchello supports code-based and automatic discounts across four categories — product, order, Buy-X-Get-Y (BOGO), and free shipping — configured in the backoffice and evaluated server-side whenever a basket changes. For `ICheckoutDiscountService` C# integration, see [Checkout Steps](../checkout/checkout-steps.md).

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/discounts</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Discounts Engine](../assets/screenshots/backoffice-discounts.png){ loading=lazy }

<figcaption><strong>Discount Engine:</strong> Manage automatic and code-based promotions with live status tabs, segment targeting, stacking priorities, and usage counters.</figcaption>
</figure>

## Categories, Methods, Value Types & Rules

| Enum | Values | Source |
| --- | --- | --- |
| `DiscountCategory` | `AmountOffProducts`, `AmountOffOrder`, `BuyXGetY`, `FreeShipping` | [`DiscountCategory.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Models/DiscountCategory.cs) |
| `DiscountMethod` | `Code` (entered at checkout), `Automatic` (auto-evaluated) | [`DiscountMethod.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Models/DiscountMethod.cs) |
| `DiscountValueType` | `FixedAmount`, `Percentage`, `Free` (100% off, `BuyXGetY`) | [`DiscountValueType.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Models/DiscountValueType.cs) |
| `DiscountRequirementType` | `None`, `MinimumPurchaseAmount`, `MinimumQuantity` | [`DiscountRequirementType.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Models/DiscountRequirementType.cs) |

- **Tax-aware math (`ApplyAfterTax`):** Default `false` (applied pre-tax). Setting `ApplyAfterTax = true` calculates savings on the tax-inclusive total and reverse-calculates the pre-tax discount (e.g., 10% off £120 inc. tax = £12 saved).
- **`AmountOffProducts`:** Line-by-line via `DiscountTargetRule` (`IsExclusion` supported) across [`DiscountTargetType`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Models/DiscountTargetType.cs): `AllProducts`, `SpecificProducts` (`ProductId`/`ProductRootId`), `Collections`, `ProductFilters`, `ProductTypes`, `Suppliers`, `Warehouses`.
- **`AmountOffOrder`:** Fixed or percentage off running order subtotal.
- **`BuyXGetY`:** Evaluated by [`IBuyXGetYCalculator`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Services/Interfaces/IBuyXGetYCalculator.cs) via `DiscountBuyXGetYConfig`: `BuyXTriggerType` (`MinimumQuantity`/`MinimumPurchaseAmount`), buy/get `DiscountTargetType` rules, `DiscountValueType`, `BuyXGetYSelectionMethod` (`Cheapest`/`MostExpensive`), and `PerOrderUsageLimit`.
- **`FreeShipping`:** Uses `DiscountFreeShippingConfig` (`FreeShippingCountryScope`: `AllCountries`/`SelectedCountries`/`ExcludedCountries`; optional `ExcludeRatesOverAmount`/`ExcludeRatesOverValue`; optional `AllowedShippingOptionIds`). On multi-group baskets, **every** `DiscountContext.SelectedShippingOptionIds` entry must be allowed (no partial match).
- **Priority & stacking:** Combinable discounts sort by `Priority` (lower runs first, default `1000`) against a running subtotal. Two discounts stack only when **both** permit combining with each other's category (`CanCombineWithProductDiscounts`, `CanCombineWithOrderDiscounts`, `CanCombineWithShippingDiscounts`).
- **Composable Rule Trees, Pools & Adjusters:** Nest `ALL`/`ANY`/`FUNNEL` conditions across 5 built-in `IDiscountRuleProvider`s (`country`, `order-property`, `line-item-property`, `payment-method`, `shipping-method`) or custom plugins ([Discount Rules & External Adapters](../extending/discount-rules-and-adapters.md)). Supports bulk single-use coupon pools (`DiscountCouponCode` + CSV export), multi-bracket volume/spend tiers (`DiscountTierConfig`), and `IPriceAdjuster` / `IAmountAdjuster` hooks.

## Checkout API & Lifecycle

Endpoints on [`CheckoutApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutApiController.cs):

| Method | Route | Behavior & Status Codes |
| --- | --- | --- |
| `POST` | `/api/merchello/checkout/discount/apply` | Applies `{ "code": "SAVE10" }` and refreshes automatic discounts. `200`, `400` (invalid/unmet), or **`429 Too Many Requests`** (**5 attempts/min per basket**). |
| `DELETE` | `/api/merchello/checkout/discount/{discountId}` | Removes discount by `discountId` and refreshes automatic discounts. |

Both return `ApplyDiscountResponseDto` (`{ success, message, basket, discountDelta, warnings }`, where `discountDelta` is the absolute change in `displayDiscount`).

```javascript
async function applyDiscountCode(code) {
    const res = await fetch('/api/merchello/checkout/discount/apply', {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ code })
    });
    const r = await res.json();
    return (!res.ok || !r.success) ? { error: r.message } : { basket: r.basket, delta: r.discountDelta };
}
// Remove: fetch(`/api/merchello/checkout/discount/${discountId}`, { method: 'DELETE' })
```

**Automatic evaluation lifecycle (`ICheckoutDiscountService` + `IDiscountEngine`):** Re-evaluates automatically on basket changes (also applying any active [Google Auto Discount](../product-feeds/product-feeds-overview.md#google-auto-discount-pv2jwt)), address saves, shipping selection (`FreeShipping`), and code apply/remove. Invalidated discounts remove themselves with a warning. At invoice creation, discounts freeze as negative-amount line items and usage records atomically via `IDiscountService.TryRecordUsageAsync()` (`TotalUsageLimit`, `PerCustomerUsageLimit`). `DiscountStatusJob` transitions `Scheduled → Active → Expired`.

## Basket Display, Segment Targeting & Multi-Currency

`CheckoutBasketDto` (and `OrderConfirmationDto`) expose:

| Field | Use Case |
| --- | --- |
| `discount` / `formattedDiscount` | Store-currency total (calculations/reporting) |
| `displayDiscount` / `formattedDisplayDiscount` | Customer display currency (tax-exclusive) |
| `taxInclusiveDisplayDiscount` / `formattedTaxInclusiveDisplayDiscount` | Customer display currency when `DisplayPricesIncTax = true` |
| `appliedDiscounts` | `[{ id, name, code, amount, formattedAmount, isAutomatic }]` (`code: null`, `isAutomatic: true` for auto discounts) |

### Segment Targeting

Each rule in `Discount.EligibilityRules` uses [`DiscountEligibilityType`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Models/DiscountEligibilityType.cs): `AllCustomers`, `CustomerSegments` (manual or automated [customer segments](../customers/customer-management.md#customer-segments), checked via `ICustomerSegmentService.IsCustomerInSegmentAsync()`), or `SpecificCustomers` (explicit customer ID allow-list).

**Multi-currency invariants:** Basket discount amounts remain in **store currency**; display fields calculate on the fly (`amount * rate`); invoice creation divides (`amount / rate`), locks the FX rate, and persists `DiscountInStoreCurrency` for reporting. Always render DTO display fields rather than hand-converting ([Multi-Currency Overview](../multi-currency/multi-currency-overview.md)).

## Related Topics

- [Checkout Steps](../checkout/checkout-steps.md): `ICheckoutDiscountService` usage and lifecycle
- [Customers & Segments](../customers/customer-management.md#customer-segments): segment-gated eligibility
- [Multi-Currency Overview](../multi-currency/multi-currency-overview.md)
- [Services & APIs Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/services-and-apis.md): internal discount service catalog
