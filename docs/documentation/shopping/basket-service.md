---
description: Manage server-side baskets in C# and Razor with ICheckoutService, including anonymous-to-member basket merging, add-ons, concurrency retries, and currency preferences.
---

# Basket Service (C#)

[`ICheckoutService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutService.cs) is the server-side API for reading, mutating, merging, and calculating baskets in ASP.NET Core controllers, Razor views, and background/custom services.

!!! info "Which should I use? C# Service vs. REST API"
    - **Use `ICheckoutService` (this page)** when rendering server-side Razor pages (like a `/basket` MVC controller), handling member login hooks (merging a guest cart into a member's account), or mutating baskets from server-side C# code.
    - **Use the [Basket REST API](./basket-api.md)** for browser interactions. Add to Basket buttons, slide-out mini-carts, live quantity steppers, and headless SPAs (React, Vue, Alpine.js, vanilla JS).

!!! warning "Single source of truth invariant"
    Always let `ICheckoutService.CalculateBasketAsync()` compute subtotals, discounts, tax, and totals, never duplicate basket math in controllers, views, or JS. Stored basket amounts always stay in **store currency**; display currency is applied on the fly.

## Core Concepts

- **Store-currency storage:** `Basket.SubTotal`, `Discount`, `AdjustedSubTotal`, `Tax`, `Shipping`, `Total`, and line item prices are persisted in **store currency**. `Basket.Currency` and `Basket.CurrencySymbol` store the customer's display currency preference only.
- **Anonymous-to-member basket merging:** Anonymous shoppers are tracked with the `MerchBasketId` cookie (30-day expiry, `HttpOnly`, `Secure`, `SameSite=Lax` by default; `SameSite`, `Domain`, and `Path` can be overridden via `Merchello:Cookies` for split-origin SPAs; see the [Headless & SPA Guide](../getting-started/headless-spa-guide.md)). When a shopper signs in and you call `GetBasket(new GetBasketParameters { CustomerId = customer.Id })`, Merchello automatically merges any anonymous cookie basket into the customer's persisted basket.
- **Built-in concurrency retries:** Basket writes track `ConcurrencyStamp` and automatically retry `DbUpdateConcurrencyException` up to 3 times.
- **Line item types:** A basket contains product variants (`LineItemType.Product`), custom items, linked add-ons (`LineItemType.Addon`), and discount rows (`LineItemType.Discount`, stored with negative amounts).

## Reading the Basket (SSR)

```csharp
// Current visitor (resolves via HttpContext.Items cache -> CustomerId / MerchBasketId cookie)
var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
if (basket == null || basket.LineItems.Count == 0)
{
    // Render empty basket state
}

// Immediately after member login: merge any guest cookie basket into the customer's basket
var mergedBasket = await checkoutService.GetBasket(
    new GetBasketParameters { CustomerId = customer.Id }, ct);
```

`GetBasket` checks `HttpContext.Items` first (per-request cache) before querying the database, and returns `null` when no basket exists yet.

## Adding Items

### Prefer `AddProductWithAddonsAsync`

Use `AddProductWithAddonsAsync` whenever adding a catalog product. Unlike low-level line-item helpers, it validates `Quantity > 0`, product existence, `AvailableForPurchase`, and add-on option rules, creates the parent product plus linked add-on line items together, persists the basket with concurrency retry, and recalculates totals and automatic discounts:

```csharp
var result = await checkoutService.AddProductWithAddonsAsync(
    new AddProductWithAddonsParameters
    {
        ProductId = variantId, // Purchasable Product (variant) ID, not ProductRoot.Id
        Quantity = 1,
        Addons = [new AddonSelectionDto { OptionId = giftWrapOptionId, ValueId = yesValueId }]
    }, ct);

if (result.Success)
{
    var updatedBasket = result.Basket;
    var addedItem = result.ProductLineItem;
}
else
{
    var error = result.ErrorMessage;
}
```

*(Full warehouse stock validation and stock reservation occur when checkout initiates payment via `IInventoryService`.)*

### Low-Level Line Item Helpers

Only drop down to `CreateLineItem` / `AddToBasket` when adding non-catalog custom items or managing an already-loaded basket instance:

```csharp
var lineItem = checkoutService.CreateLineItem(product, quantity: 2);

// Loads/creates basket, persists with concurrency retry, and sets the MerchBasketId cookie:
await checkoutService.AddToBasket(new AddToBasketParameters { ItemToAdd = lineItem }, ct);

// Or mutate an already-loaded basket in memory (caller persists via SaveBasketAsync):
await checkoutService.AddToBasketAsync(basket, lineItem, countryCode, ct);
```

## Updating, Removing, and Clearing

```csharp
// Update quantity (recalculates totals & discounts; quantity <= 0 removes that line item)
await checkoutService.UpdateLineItemQuantity(lineItemId, quantity: 3, countryCode: null, ct);

// Preferred for removal: deletes the line item AND any linked add-ons or product discounts
await checkoutService.RemoveLineItem(lineItemId, countryCode: null, ct);

// Permanently delete the basket (fires cancelable BasketClearingNotification + BasketClearedNotification)
await checkoutService.DeleteBasket(basketId, ct);
```

!!! tip "Why `RemoveLineItem` is preferred over setting quantity to `0`"
    While `UpdateLineItemQuantity(id, 0)` removes that single row (publishing `BasketItemRemovingNotification` / `BasketItemRemovedNotification`), **`RemoveLineItem`** also cleans up dependent add-on line items and product-linked discounts attached to that parent item.

## Display Currency Preference

When a shopper switches display currency:

```csharp
var result = await checkoutService.ConvertBasketCurrencyAsync(
    new ConvertBasketCurrencyParameters { NewCurrencyCode = "EUR" }, ct);

if (!result.Success)
{
    // Exchange rate unavailable or cancelled by a BasketCurrencyChangingNotification handler
}
```

`ConvertBasketCurrencyAsync` checks that an exchange rate exists, fires `BasketCurrencyChangingNotification` (cancelable) and `BasketCurrencyChangedNotification`, and updates `Basket.Currency` / `CurrencySymbol` **without changing stored store-currency amounts**. Use `EnsureBasketCurrencyAsync` when synchronizing silently before invoice or payment creation without firing notifications.

## Checking for Digital Products

Digital products require a customer account (guest checkout is disallowed). Pass the loaded basket to check:

```csharp
bool hasDigital = await checkoutService.BasketHasDigitalProductsAsync(
    new BasketHasDigitalProductsParameters { Basket = basket }, ct);
```

## SSR Basket Page Example (Starter Site)

From [BasketController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Basket/Controllers/BasketController.cs) (paired with [Basket.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Basket.cshtml)):

```csharp
public async Task<IActionResult> Basket(
    Umbraco.Cms.Web.Common.PublishedModels.Basket model,
    CancellationToken ct)
{
    var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
    var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
    var currencySymbol = (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello.CurrencySymbol;

    if (basket == null || basket.LineItems.Count == 0)
    {
        ViewBag.BasketData = storefrontDtoMapper.MapBasket(null, displayContext, currencySymbol);
    }
    else
    {
        var availability = await storefrontContext.GetBasketAvailabilityAsync(basket.LineItems, ct: ct);
        ViewBag.BasketData = storefrontDtoMapper.MapBasket(basket, displayContext, currencySymbol, availability);
    }

    return CurrentTemplate(model);
}
```

## Next Steps

- [Basket API (JavaScript)](./basket-api.md): client-side `fetch()` recipes for Add to Cart, mini-carts, and shipping estimates
- [Checkout Flow](../checkout/checkout-flow.md): transition shoppers from basket to built-in or headless checkout
- [Storefront Context](../storefront/storefront-context.md): country, currency, and availability services
