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
- **`FreeShipping` (Full, Percentage, Fixed & Multi-Warehouse):** Uses `DiscountFreeShippingConfig` (`FreeShippingCountryScope`: `AllCountries`/`SelectedCountries`/`ExcludedCountries`; optional `ExcludeRatesOverAmount`/`ExcludeRatesOverValue`; optional `AllowedShippingOptionIds`) with `DiscountValueType.Free` (`100%` off), `Percentage` (e.g. `50%` off shipping), or `FixedAmount` (e.g. `$10` off shipping). On multi-warehouse baskets, Merchello evaluates `AllowedShippingOptionIds` and `ExcludeRatesOverAmount` **per shipping group** so eligible warehouse shipments are discounted without all-or-nothing rejection.
- **Caps, First-Order-Only & Channel/Market Scoping:** Set `MaxDiscountAmount` to cap maximum savings on any category (proportionally scaled across product/BXGY lines), toggle `FirstOrderOnly = true` to restrict promotions to first-time buyers (enforced by both `CustomerId` and normalized guest email while ignoring cancelled/deleted orders and the active basket's unpaid invoice), and optionally scope discounts to `AllowedChannels` (`web`, `ucp`, `draft`, `api`, `pos`) and/or `AllowedMarketIds`.
- **Priority vs. Best Discount Wins (`MerchelloStore.DiscountSelectionMode`):** Configure conflict resolution in **Merchello → Configuration → Store Settings → General & Policies → Store & Currency**: **`Priority`** *(default)* evaluates compatible discounts by ascending `Priority` (lower runs first, default `1000`); **`BestDiscountWins`** evaluates valid combinable subsets and automatically applies the combination that saves the shopper the most money. Two discounts stack only when **both** permit combining with each other's category (`CanCombineWithProductDiscounts`, `CanCombineWithOrderDiscounts`, `CanCombineWithShippingDiscounts`).
- **Store-scoped promo codes:** In multi-store setups, discounts are scoped per store so two stores can run identical promo codes (e.g. `WELCOME10`) with completely independent rules and values.

## Composable Rules, Coupon Pools, Tiers & Fee Waivers

Beyond basic product/order/BXGY/free-shipping promotions, Merchello includes enterprise promotion primitives directly on `Discount`:

### 1. Composable Rule Trees (`DiscountRuleNode` / `DiscountRuleGroupOperator`)

Compose nested **`All` (`0`)**, **`Any` (`1`)**, and **`Funnel` (`2`)** rule groups with optional `Negate` inversion across **5 built-in `IDiscountRuleProvider`s** (`GET /umbraco/api/v1/discounts/rule-providers`): `country`, `line-item-property`, `order-property`, `payment-method`, and `shipping-method`—plus any custom C# rule provider ([Discount Rules, Adjusters & Adapters](../extending/discount-rules-and-adapters.md)):

```json
{
  "nodeType": "Group",
  "operator": "All",
  "children": [
    { "nodeType": "Rule", "ruleAlias": "country", "settings": { "countries": "GB,IE" } },
    { "nodeType": "Rule", "ruleAlias": "payment-method", "settings": { "methodAlias": "card" } }
  ]
}
```

### 2. Multi-Bracket Spend / Quantity Tiers (`DiscountTier`)

Configure stepped rewards on `Discount.Tiers` (`TieredConfigJson`) using `MinThreshold`, optional `MaxThreshold`, `ValueType` (`Percentage` or `FixedAmount`), and `Value` (for example, spend `$100` → 10% off, spend `$250` → 20% off, spend `$500+` → 30% off).

### 3. Bulk Single-Use Coupon Pools (`DiscountCouponCode`)

Enable `IsBulkCodePool = true` to generate thousands of unique, single-use promotional codes under one campaign (`DiscountsApiController`):

- `POST /umbraco/api/v1/discounts/{id}/bulk-codes` (`GenerateBulkCouponCodesDto` — prefix, count, length, `maxRedemptions`, `expiresAtUtc`, optional `batchName`)
- `GET /umbraco/api/v1/discounts/{id}/bulk-codes?page=&pageSize=&batchName=&redeemedOnly=`
- `GET /umbraco/api/v1/discounts/{id}/bulk-codes/export?batchName=&redeemedOnly=` *(keyset-streamed UTF-8 BOM CSV with spreadsheet formula neutralization — exports tens of thousands of codes with constant memory)*
- `DELETE /umbraco/api/v1/discounts/{id}/bulk-codes/{codeId}`

### 4. Payment Method Fee Waivers & Google Feed Promotions

- **Payment Fee Waivers (`DiscountRewardType.PaymentFee = 10`):** Set `RewardType = DiscountRewardType.PaymentFee` (instead of `Standard = 0`) to waive or reduce a gateway surcharge (`LineItemType.PaymentFee = 50`) for VIP segments or orders above a threshold ([Payment System & Method Fees](../payments/payment-system-overview.md)).
- **Google Merchant Center Promotions:** Set `ShowInFeed = true` and `FeedPromotionName` to automatically publish eligible discounts into your Google Promotions XML feed ([Product Feeds Overview](../product-feeds/product-feeds-overview.md)).

## Shareable Discount Links

Merchello supports frictionless campaign URLs that capture a promotional code before the shopper even adds items to their basket ([`DiscountLinkController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/DiscountLinkController.cs), [`DiscountLinkMiddleware.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Middleware/DiscountLinkMiddleware.cs), [`PendingDiscountCodeService.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Services/PendingDiscountCodeService.cs)):

- **Dedicated redirect route:** `GET /discount/{code}` (plus store-prefixed `/{storePrefix}/discount/{code}` and `/{storePrefix1}/{storePrefix2}/discount/{code}`) stores the code, applies it immediately if the shopper already has a non-empty basket, and redirects to a validated local `?redirect=` / `?returnUrl=` destination (defaulting to the store home URL). Arbitrary unconfigured prefixes return `404` so CMS routes are never shadowed.
- **Query-parameter capture (`?discount=CODE`):** `DiscountLinkMiddleware` intercepts `?discount=CODE` on `GET` storefront page requests, persists the code, applies it to any existing basket, and issues a `302` redirect stripping `discount` from the URL while preserving all other query parameters (`Cache-Control: no-store`).
- **Signed pending cookie & DTO visibility:** Codes are persisted for **7 days** in a Data Protection-signed, store-partitioned `HttpOnly` cookie (`Merchello.PendingDiscount`) and automatically applied as soon as eligible items are added to the basket (permanently invalid/expired/exhausted codes clear automatically; unmet minimum-spend codes remain pending). Active pending codes are exposed as `pendingDiscountCode` on `StorefrontContextDto`, `StorefrontBasketDto`, `CheckoutBasketDto`, `CheckoutStateDto`, `InitializeCheckoutResponseDto`, and `BasketOperationResultDto`.
- **Rate limiting:** Both `GET /discount/{code}` and `?discount=CODE` middleware capture are rate-limited to **30 requests/min per IP** (`discount-link:{ip}`).

## Checkout API & Lifecycle

Endpoints on [`CheckoutApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/CheckoutApiController.cs):

| Method | Route | Behavior & Status Codes |
| --- | --- | --- |
| `POST` | `/api/merchello/checkout/promo-code/apply` | Unified promo input accepting `ApplyPromoCodeRequestDto` (`{ "code": "...", "pin": "..." }`, optional `pin` for PIN-protected gift cards) and returning `ApplyPromoCodeResponseDto` (`{ success, appliedType ("discount" \| "gift_card"), message, basket, discountDelta, warnings, giftCardResult }`). Respects `HideGiftCardInputWhenUnused` and draft-locked baskets (gift cards remain allowed while promotional discounts are locked). Rate-limited **15 requests/min per IP** (`discount-code-ip:{ip}`). |
| `POST` | `/api/merchello/checkout/discount/apply` | Applies `{ "code": "SAVE10" }` and refreshes automatic discounts. Returns `ApplyDiscountResponseDto` (`{ success, message, basket, discountDelta, warnings }`). `200`, `400` (invalid/unmet), or **`429 Too Many Requests`** (**5 attempts/min per basket**). |
| `DELETE` | `/api/merchello/checkout/discount/{discountId}` | Removes discount by `discountId` and refreshes automatic discounts, returning `ApplyDiscountResponseDto`. |

For `/discount/apply` and `DELETE /discount/{discountId}`, `discountDelta` is the absolute change in `displayDiscount`. For `/promo-code/apply`, inspect `appliedType` (`"discount"` vs `"gift_card"`) to handle either `basket` / `discountDelta` or `giftCardResult`.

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
