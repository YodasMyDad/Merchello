# Discounts

Merchello supports code-based and automatic discounts across four categories: product discounts, order discounts, Buy-X-Get-Y (BOGO), and free shipping. Rules are configured in the backoffice and evaluated server-side during basket calculation. For service-level basket integration (`ICheckoutDiscountService`), see [Checkout Discounts](../checkout/checkout-discounts.md).

## Categories, Methods, and Value Types

| Enum | Values | Source |
| --- | --- | --- |
| `DiscountCategory` | `AmountOffProducts`, `AmountOffOrder`, `BuyXGetY`, `FreeShipping` | [`DiscountCategory.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Models/DiscountCategory.cs) |
| `DiscountMethod` | `Code` (customer enters at checkout), `Automatic` (evaluated automatically) | [`DiscountMethod.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Models/DiscountMethod.cs) |
| `DiscountValueType` | `FixedAmount`, `Percentage`, `Free` (100% off, used by `BuyXGetY`) | [`DiscountValueType.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Accounting/Models/DiscountValueType.cs) |
| `DiscountRequirementType` | `None`, `MinimumPurchaseAmount`, `MinimumQuantity` | [`DiscountRequirementType.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Models/DiscountRequirementType.cs) |

!!! note "Tax-aware math (`ApplyAfterTax`)"
    Setting `ApplyAfterTax = true` on a discount calculates the saving against the tax-inclusive total and reverse-calculates the pre-tax discount amount (e.g. 10% off £120 inc. tax = £12 saved). Default is `false` (applied to pre-tax subtotal).

### Category Rules & Stacking

- **`AmountOffProducts`** — applied line by line to matching items via `DiscountTargetRule` (`IsExclusion` supported). Valid [`DiscountTargetType`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Models/DiscountTargetType.cs) values: `AllProducts`, `SpecificProducts` (matches `ProductId` or `ProductRootId`), `Collections`, `ProductFilters`, `ProductTypes`, `Suppliers`, and `Warehouses`.
- **`AmountOffOrder`** — applied to the running order subtotal (fixed or percentage).
- **`BuyXGetY`** — calculated by [`IBuyXGetYCalculator`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Services/Interfaces/IBuyXGetYCalculator.cs) using `DiscountBuyXGetYConfig`: trigger (`BuyXTriggerType`: `MinimumQuantity` or `MinimumPurchaseAmount`), buy/get target rules (`DiscountTargetType` + target GUIDs), reward value (`DiscountValueType`), selection (`BuyXGetYSelectionMethod`: `Cheapest` or `MostExpensive`), and `PerOrderUsageLimit`.
- **`FreeShipping`** — uses `DiscountFreeShippingConfig` (`FreeShippingCountryScope`: `AllCountries`, `SelectedCountries`, `ExcludedCountries`; optional `ExcludeRatesOverAmount`/`ExcludeRatesOverValue`; optional `AllowedShippingOptionIds`). When a basket has multiple shipping groups, every entry in `DiscountContext.SelectedShippingOptionIds` must be allowed — partial matches do not qualify.
- **Priority & stacking** — combinable discounts are sorted by `Priority` (lower runs first, default `1000`) and applied sequentially against a running subtotal. Two discounts stack only when **both** allow combining with each other's category (`CanCombineWithProductDiscounts`, `CanCombineWithOrderDiscounts`, `CanCombineWithShippingDiscounts`).

## Storefront Checkout API

Endpoints live on [`CheckoutApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutApiController.cs).

| Method | Route | Behavior |
| --- | --- | --- |
| `POST` | `/api/merchello/checkout/discount/apply` | Validates and applies `{ "code": "SAVE10" }`; refreshes automatic discounts |
| `DELETE` | `/api/merchello/checkout/discount/{discountId}` | Removes a promotional discount; refreshes automatic discounts |

Both endpoints return `ApplyDiscountResponseDto`:

```json
{
    "success": true,
    "message": "Discount applied successfully.",
    "basket": { "...": "..." },
    "discountDelta": 5.00
}
```

On failure (HTTP `400`), `success` is `false` and `message` explains why (expired, minimum requirement not met, usage limit reached, customer ineligible, etc.). `discountDelta` reports the absolute change in `displayDiscount` (display currency).

### Checkout Runtime JavaScript

`/App_Plugins/Merchello/js/checkout/services/api.js` (source: [`Client/public/js/checkout/services/api.js`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Client/public/js/checkout/services/api.js)) exports `checkoutApi`:

```js
const applied = await checkoutApi.applyDiscount("SAVE10");
if (applied.success) {
    // applied.basket has updated totals; applied.discountDelta has display-currency delta
}
await checkoutApi.removeDiscount(discountId);
```

## Automatic Discounts & Checkout Lifecycle

Automatic discounts require no storefront API call — `ICheckoutDiscountService` (implemented via [`ICheckoutDiscountService.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutDiscountService.cs) and [`IDiscountEngine.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Services/Interfaces/IDiscountEngine.cs)) re-evaluates them on every basket-affecting change:

1. **Basket changes** (add/remove/quantity) — evaluates automatic discounts and applies any active [Google Auto Discount](../advanced/google-auto-discount.md).
2. **Addresses saved** — refreshes location-dependent discounts.
3. **Shipping selected** — refreshes shipping-dependent discounts (e.g. `FreeShipping`).
4. **Code applied/removed** — validates the code and refreshes automatic discounts.
5. **Invoice creation** — freezes discounts as negative-amount line items on the invoice and records usage atomically via `IDiscountService.TryRecordUsageAsync()` (enforcing `TotalUsageLimit` and `PerCustomerUsageLimit`).

If a basket change invalidates an applied discount (e.g. dropping below `MinimumPurchaseAmount`), it is automatically removed with a warning message. `DiscountStatusJob` transitions scheduled discounts (`Scheduled` → `Active` → `Expired`).

## Basket & Confirmation Display

Discounts are stored on the basket as negative-amount line items and surfaced on `CheckoutBasketDto` (and matching summary fields on `OrderConfirmationDto`):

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

```html
<template x-if="formattedDisplayDiscount && discount > 0">
    <div class="text-success">You saved <span x-text="formattedDisplayDiscount"></span></div>
</template>
<template x-for="d in appliedDiscounts" :key="d.id">
    <div class="d-flex justify-content-between">
        <span x-text="d.code ? d.name + ' (' + d.code + ')' : d.name"></span>
        <span class="text-success" x-text="'-' + d.formattedAmount"></span>
    </div>
</template>
```

## Segment Targeting

Each rule in `Discount.EligibilityRules` uses [`DiscountEligibilityType`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Discounts/Models/DiscountEligibilityType.cs):

- `AllCustomers` — no restriction
- `CustomerSegments` — members of specified [customer segments](../customers/customer-segments.md) (manual or automated), checked internally via `ICustomerSegmentService.IsCustomerInSegmentAsync()`
- `SpecificCustomers` — explicit customer ID allow-list

## Multi-Currency Invariants

Basket amounts — including discounts — stay in **store currency** regardless of display currency. Display fields are computed on the fly (`amount * rate`); invoice creation converts to presentment currency (`amount / rate`), locks the exchange rate, and stores `DiscountInStoreCurrency` for reporting. Always render DTO-provided display fields rather than hand-converting. See [Multi-Currency Overview](../multi-currency/multi-currency-overview.md).

## Related Topics

- [Checkout Discounts](../checkout/checkout-discounts.md) — `ICheckoutDiscountService` usage
- [Customer Segments](../customers/customer-segments.md) — segment-gated eligibility
- [Multi-Currency Overview](../multi-currency/multi-currency-overview.md) — exchange-rate invariants
- [Services & APIs Reference](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/services-and-apis.md) — internal discount service catalog
