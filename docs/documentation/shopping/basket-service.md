---
description: Manage server-side baskets in C# and Razor with ICheckoutService, including anonymous-to-member basket merging, add-ons, concurrency retries, and currency preferences.
---

# Basket Service (C#)

[`ICheckoutService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutService.cs) is the server-side C# API for reading, mutating, merging, and calculating baskets in ASP.NET Core controllers, Razor views, and custom services. For browser interactions (Add to Basket buttons, mini-carts, quantity steppers, and headless SPAs), use the [Storefront & Basket REST API](../api/storefront-api.md).

!!! warning "Single source of truth invariant"
    Always let `ICheckoutService.CalculateBasketAsync()` compute subtotals, discounts, tax, and totals—never duplicate basket math in controllers, views, or JS. Stored basket amounts stay in **store currency**; display currency is applied on the fly.

## Core Concepts

- **Store-currency storage:** `Basket.SubTotal`, `Discount`, `AdjustedSubTotal`, `Tax`, `Shipping`, `Total`, and line item prices persist in **store currency**. `Basket.Currency` and `Basket.CurrencySymbol` store the customer's display currency preference only.
- **Anonymous-to-member merging:** Anonymous shoppers use the `MerchBasketId` cookie (30-day expiry, `HttpOnly`, `Secure`, `SameSite=Lax`; override `SameSite`/`Domain`/`Path` via `Merchello:Cookies` for split-origin SPAs—see [Headless & SPA Guide](../getting-started/headless-spa-guide.md)). Calling `GetBasket(new GetBasketParameters { CustomerId = customer.Id })` after sign-in automatically merges any anonymous cookie basket into the customer's persisted basket.
- **Concurrency retries:** Writes track `ConcurrencyStamp` and automatically retry `DbUpdateConcurrencyException` up to 3 times.
- **Line item types:** `LineItemType.Product` (variants), custom items, linked add-ons (`LineItemType.Addon`), and discounts (`LineItemType.Discount`, stored with negative amounts).

## Reading & Adding Items

```csharp
// Current visitor (HttpContext.Items cache -> CustomerId / MerchBasketId cookie; null if none)
var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);

// After member login: merges any guest cookie basket into the customer's basket
var merged = await checkoutService.GetBasket(new GetBasketParameters { CustomerId = customer.Id }, ct);

// Preferred for catalog products: validates Quantity > 0, existence, AvailableForPurchase & add-on rules,
// creates parent + linked add-on line items, persists with concurrency retry, recalculates totals & discounts
var result = await checkoutService.AddProductWithAddonsAsync(new AddProductWithAddonsParameters
{
    ProductId = variantId, // Purchasable Product (variant) ID, not ProductRoot.Id
    Quantity = 1,
    Addons = [new AddonSelectionDto { OptionId = giftWrapOptionId, ValueId = yesValueId }],
    CustomProperties = new Dictionary<string, string> { ["engraving"] = "J. Smith" }, // distinct sets prevent merging
    SellingPlanId = monthlyPlanId // optional Subscribe & Save / recurring subscription plan
}, ct);
// result.Success -> result.Basket, result.ProductLineItem; else result.ErrorMessage
```

*(Full warehouse stock validation and stock reservation occur when checkout initiates payment via `IInventoryService`.)*

Only use low-level helpers for non-catalog custom items or already-loaded basket instances:

```csharp
var basket = await checkoutService.CreateBasketAsync(currency: null, currencySymbol: null, customerId: null, ct);
var lineItem = checkoutService.CreateLineItem(product, quantity: 2);
await checkoutService.AddToBasket(new AddToBasketParameters { ItemToAdd = lineItem }, ct); // persists + sets cookie
await checkoutService.AddToBasketAsync(basket, lineItem, countryCode, ct);                 // in-memory; caller calls SaveBasketAsync
```

## Updating, Removing, Currency & Digital / Subscription Checks

```csharp
// Quantity update (recalculates totals & discounts; quantity <= 0 removes only that row)
await checkoutService.UpdateLineItemQuantity(lineItemId, quantity: 3, countryCode: null, ct);

// Preferred removal: deletes the line item AND linked add-ons / product discounts
await checkoutService.RemoveLineItem(lineItemId, countryCode: null, ct);

// Permanently delete basket (fires cancelable BasketClearingNotification + BasketClearedNotification)
await checkoutService.DeleteBasket(basketId, ct);

// Switch display currency without altering store-currency amounts
// (verifies exchange rate, fires cancelable BasketCurrencyChangingNotification + BasketCurrencyChangedNotification;
//  use EnsureBasketCurrencyAsync to sync silently before invoicing/payment)
var fx = await checkoutService.ConvertBasketCurrencyAsync(
    new ConvertBasketCurrencyParameters { NewCurrencyCode = "EUR" }, ct);

// Check whether basket contains digital products (disables guest checkout; recurring subscriptions also require auth)
bool hasDigital = await checkoutService.BasketHasDigitalProductsAsync(
    new BasketHasDigitalProductsParameters { Basket = basket }, ct);
```

!!! note "Digital products & subscriptions require authentication"
    Both **digital products** (`BasketHasDigitalProductsAsync`) and **subscription line items** (added with a `SellingPlanId`) disable guest checkout and require an authenticated Umbraco Member at checkout regardless of the store's `GuestCheckoutPolicy`.

### Additional `ICheckoutService` Operations

| Method | Purpose |
|--------|---------|
| `CreateBasketAsync(currency?, currencySymbol?, customerId?, ct)` | Async basket creation resolving store currency settings without sync-over-async blocking |
| `SetFulfillmentModeAsync(parameters, ct)` | Switches checkout between `"ship"` and Click & Collect `"pickup"`, updating destination, tax, and shipping options |
| `SaveOrderNotesAsync(parameters, ct)` | Saves `CustomerNote`, `DeliveryInstructions`, `IsGift`, and `GiftMessage` onto the basket, session, and any unpaid checkout invoice |
| `RefreshBasketMarketPricingAsync(basket, countryCode, currencyCode, ct)` | Re-resolves Market and fixed `PriceList` line item pricing when shipping country or presentment currency changes (no-op for draft-locked baskets) |
| `ResolveLineItemPriceAsync(basket, lineItem, product, countryCode, ct)` | Resolves Market / `PriceList` pricing (including `PresentmentUnitPriceOverride` and `PricesIncludeTax`) for a newly created line item |
| `RefreshRecoveredBasketAsync(basket, ct)` | Refreshes catalog prices, totals, and discounts on an abandoned-cart recovery basket, returning customer-facing warning notices |
| `CloneRecoveredBasketForGuestAsync(sourceBasket, ct)` | Clones a customer-owned recovered basket into an anonymous guest basket with country/region-only addresses (never leaking saved PII or `TaxExempt` privileges) |

!!! warning "CSRF protection on `POST /basket/clear` and `POST /custom-uploads`"
    When calling `POST /api/merchello/storefront/basket/clear` or `POST /api/merchello/storefront/custom-uploads` from custom browser JS or headless SPAs, send a `StorefrontCsrfValidator` header (`X-Requested-With: fetch` or `X-Merchello-Csrf`) from a trusted `Origin`; requests without it are rejected with `403 Forbidden`.

## SSR Basket Page Example (Starter Site)

From [BasketController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Basket/Controllers/BasketController.cs) ([Basket.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Basket.cshtml)):

```csharp
public async Task<IActionResult> Basket(
    Umbraco.Cms.Web.Common.PublishedModels.Basket model, CancellationToken ct)
{
    var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
    var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
    var currencySymbol = (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello.CurrencySymbol;

    if (basket == null || basket.LineItems.Count == 0)
    {
        var emptyDto = storefrontDtoMapper.MapBasket(null, displayContext, currencySymbol);
        emptyDto.PendingDiscountCode = pendingDiscountCodeService?.GetPendingCode();
        ViewBag.BasketData = emptyDto;
    }
    else
    {
        var availability = await storefrontContext.GetBasketAvailabilityAsync(basket.LineItems, ct: ct);
        var basketDto = storefrontDtoMapper.MapBasket(basket, displayContext, currencySymbol, availability);
        var pending = pendingDiscountCodeService?.GetPendingCode();
        basketDto.PendingDiscountCode = !string.IsNullOrWhiteSpace(pending) &&
            !(basketDto.AppliedDiscounts?.Any(d => string.Equals(d.Code, pending, StringComparison.OrdinalIgnoreCase)) ?? false)
            ? pending
            : null;
        ViewBag.BasketData = basketDto;
    }

    return CurrentTemplate(model);
}
```

## Next Steps

- [Storefront & Basket REST API](../api/storefront-api.md): JavaScript `fetch()` recipes for Add to Cart, mini-carts, and shipping estimates
- [Checkout Flow, Session & Authentication](../checkout/checkout-flow.md): transition from basket to built-in or headless checkout
- [Storefront Context](../storefront/storefront-context.md): country, currency, and availability services
