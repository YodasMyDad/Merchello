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
    Addons = [new AddonSelectionDto { OptionId = giftWrapOptionId, ValueId = yesValueId }]
}, ct);
// result.Success -> result.Basket, result.ProductLineItem; else result.ErrorMessage
```

*(Full warehouse stock validation and stock reservation occur when checkout initiates payment via `IInventoryService`.)*

Only use low-level helpers for non-catalog custom items or already-loaded basket instances:

```csharp
var lineItem = checkoutService.CreateLineItem(product, quantity: 2);
await checkoutService.AddToBasket(new AddToBasketParameters { ItemToAdd = lineItem }, ct); // persists + sets cookie
await checkoutService.AddToBasketAsync(basket, lineItem, countryCode, ct);                 // in-memory; caller calls SaveBasketAsync
```

## Updating, Removing, Currency & Digital Checks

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

// Check whether basket contains digital products (disables guest checkout)
bool hasDigital = await checkoutService.BasketHasDigitalProductsAsync(
    new BasketHasDigitalProductsParameters { Basket = basket }, ct);
```

## SSR Basket Page Example (Starter Site)

From [BasketController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Basket/Controllers/BasketController.cs) ([Basket.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Basket.cshtml)):

```csharp
public async Task<IActionResult> Basket(
    Umbraco.Cms.Web.Common.PublishedModels.Basket model, CancellationToken ct)
{
    var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
    var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
    var currencySymbol = (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello.CurrencySymbol;

    ViewBag.BasketData = basket == null || basket.LineItems.Count == 0
        ? storefrontDtoMapper.MapBasket(null, displayContext, currencySymbol)
        : storefrontDtoMapper.MapBasket(
            basket, displayContext, currencySymbol,
            await storefrontContext.GetBasketAvailabilityAsync(basket.LineItems, ct: ct));

    return CurrentTemplate(model);
}
```

## Next Steps

- [Storefront & Basket REST API](../api/storefront-api.md): JavaScript `fetch()` recipes for Add to Cart, mini-carts, and shipping estimates
- [Checkout Flow, Session & Authentication](../checkout/checkout-flow.md): transition from basket to built-in or headless checkout
- [Storefront Context](../storefront/storefront-context.md): country, currency, and availability services
