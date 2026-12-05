# Basket / Shopping Cart

[`ICheckoutService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Services/Interfaces/ICheckoutService.cs) manages basket retrieval, line item mutations, currency preferences, and total calculation.

> **Invariant:** Always let `ICheckoutService.CalculateBasketAsync()` compute basket totals — never duplicate pricing or tax math in controllers, views, or JS. Stored basket amounts remain in **store currency**; display currency is applied on the fly. See [Storefront Context](../storefront/storefront-context.md).

## Core Concepts

- **Store currency storage:** `Basket.SubTotal`, `Discount`, `AdjustedSubTotal`, `Tax`, `Shipping`, `Total`, and line item amounts are always persisted in store currency. `Basket.Currency` and `Basket.CurrencySymbol` track the customer's display currency preference.
- **Identification and merging:** Anonymous baskets are linked via the `MerchBasketId` cookie (30-day expiry, `HttpOnly`, `Secure`, `SameSite=Lax`). Passing `CustomerId` to `GetBasket` automatically merges an anonymous cookie basket into the customer's basket.
- **Concurrency:** Basket writes update `ConcurrencyStamp` and automatically retry `DbUpdateConcurrencyException` up to 3 times.
- **Line items:** Baskets hold product variants, custom items, linked add-on items (`LineItemType.Addon`), and discount items (`LineItemType.Discount`, negative amounts).

## Getting the Basket

```csharp
var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
if (basket == null || basket.LineItems.Count == 0)
{
    // Empty basket
}
```

`GetBasket` checks `HttpContext.Items` first (per-request cache), then queries by `CustomerId` and/or the `MerchBasketId` cookie. Returns `null` if no basket exists.

## Adding Items

### Add with Add-Ons (Recommended)

Use `AddProductWithAddonsAsync` for storefront add-to-cart flows. It validates `Quantity > 0`, product existence, `AvailableForPurchase`, and add-on option selections, creates the main product and linked add-on line items, persists the basket, and recalculates totals and discounts. (Full warehouse stock validation and reservation occur at checkout via `IInventoryService`.)

```csharp
var result = await checkoutService.AddProductWithAddonsAsync(
    new AddProductWithAddonsParameters
    {
        ProductId = variantId,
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

### Low-Level Add

For programmatic adds where you build the `LineItem` yourself:

```csharp
var lineItem = checkoutService.CreateLineItem(product, quantity: 2);

// Automatically loads/creates basket, persists with concurrency retry, and sets MerchBasketId cookie:
await checkoutService.AddToBasket(new AddToBasketParameters { ItemToAdd = lineItem }, ct);

// Or mutate an already-loaded basket in memory (caller saves):
await checkoutService.AddToBasketAsync(basket, lineItem, countryCode, ct);
```

## Updating, Removing, and Clearing

```csharp
// Update quantity (recalculates totals & discounts; quantity <= 0 removes the line item)
await checkoutService.UpdateLineItemQuantity(lineItemId, quantity: 3, countryCode: null, ct);

// Remove a line item AND any dependent add-ons or linked discounts
await checkoutService.RemoveLineItem(lineItemId, countryCode: null, ct);

// Permanently delete the basket (fires cancelable BasketClearingNotification + BasketClearedNotification)
await checkoutService.DeleteBasket(basketId, ct);
```

> **Note:** While `UpdateLineItemQuantity(..., 0)` removes that single line item (publishing `BasketItemRemovingNotification` / `BasketItemRemovedNotification`), always use `RemoveLineItem` when removing a parent product so linked add-ons and product discounts are cleaned up too.

## Display Currency Preference

When a customer switches display currency:

```csharp
var result = await checkoutService.ConvertBasketCurrencyAsync(
    new ConvertBasketCurrencyParameters { NewCurrencyCode = "EUR" }, ct);

if (!result.Success)
{
    // Exchange rate unavailable or cancelled by a BasketCurrencyChangingNotification handler
}
```

`ConvertBasketCurrencyAsync` validates that an exchange rate exists, fires `BasketCurrencyChangingNotification` (cancelable) and `BasketCurrencyChangedNotification`, and updates `Basket.Currency` / `CurrencySymbol` **without mutating stored amounts**. For silent synchronization before invoice or payment creation (no notifications), use `EnsureBasketCurrencyAsync`.

## Checking for Digital Products

Digital products require a customer account (no guest checkout). Pass the loaded basket in `BasketHasDigitalProductsParameters`:

```csharp
bool hasDigital = await checkoutService.BasketHasDigitalProductsAsync(
    new BasketHasDigitalProductsParameters { Basket = basket }, ct);
```

## MVC Example (Starter Site)

From [BasketController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Basket/Controllers/BasketController.cs) (view: [Basket.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Basket.cshtml)):

```csharp
public async Task<IActionResult> Basket(
    Umbraco.Cms.Web.Common.PublishedModels.Basket model,
    CancellationToken ct)
{
    var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
    var displayContext = await storefrontContext.GetDisplayContextAsync(ct);

    if (basket == null || basket.LineItems.Count == 0)
    {
        ViewBag.BasketData = storefrontDtoMapper.MapBasket(null, displayContext, _settings.CurrencySymbol);
    }
    else
    {
        var availability = await storefrontContext.GetBasketAvailabilityAsync(basket.LineItems, ct: ct);
        ViewBag.BasketData = storefrontDtoMapper.MapBasket(basket, displayContext, _settings.CurrencySymbol, availability);
    }

    return CurrentTemplate(model);
}
```
