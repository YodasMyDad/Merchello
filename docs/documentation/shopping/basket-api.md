---
description: Integrate Add to Cart, mini-cart badges, quantity updates, item availability, and shipping estimates in JavaScript using Merchello's cookie-backed Storefront Basket API.
---

# Basket API (JavaScript)

[`StorefrontApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/StorefrontApiController.cs) exposes cookie-backed JSON endpoints at `/api/merchello/storefront` for interactive Umbraco sites and headless storefronts. No authentication is required — anonymous baskets are tracked automatically via the `MerchBasketId` `HttpOnly` cookie.

!!! info "Which should I use? C# Service vs. REST API"
    - **Use the Basket REST API (this page)** from browser JavaScript — Add to Basket buttons, mini-cart drawers, live quantity steppers, shipping estimators, and headless frontends.
    - **Use the [C# Basket Service (`ICheckoutService`)](./basket-service.md)** when rendering server-side Razor pages, merging a guest cart on member login, or modifying baskets in backend C# code.

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/basket</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Interactive Storefront Basket Powered by Basket API](../assets/screenshots/storefront-basket.png){ loading=lazy }

<figcaption><strong>Cookie-Backed Storefront Basket:</strong> Powered directly by <code>/api/merchello/storefront/basket/*</code> — live quantity steppers, item removal, shipping estimator, automatic discounts, and upsells.</figcaption>
</figure>

## Copy-Paste JavaScript Recipes

### 1. Add to Cart (`POST /basket/add`)

Pass the selected **`Product.Id`** (the variant ID, **not** `ProductRoot.Id`) and any optional non-variant add-on selections. Active [Google Auto Discounts](../advanced/google-auto-discount.md) are applied automatically if present.

```javascript
async function addToBasket(variantId, quantity = 1, addons = []) {
    const res = await fetch('/api/merchello/storefront/basket/add', {
        method: 'POST',
        credentials: 'include',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
            productId: variantId, // Variant Product.Id, NOT ProductRoot.Id
            quantity,
            addons                // Optional: [{ optionId: '...', valueId: '...' }]
        })
    });

    const data = await res.json();
    if (!res.ok || !data.success) {
        throw new Error(data.message || 'Could not add item to basket');
    }

    // { success: true, message: "Added to basket", itemCount: 1, total: 29.99, formattedTotal: "£29.99" }
    return data;
}
```

### 2. Mini-Cart Badge Count (`GET /basket/count`)

Use the lightweight `/basket/count` endpoint to keep a header cart badge updated without transferring full line items (or call `GET /api/merchello/storefront/context` to fetch country, currency, and basket count in a single bootstrap request):

```javascript
async function refreshMiniCart() {
    const { itemCount, formattedDisplayTotal } = await fetch('/api/merchello/storefront/basket/count', {
        credentials: 'include'
    }).then(r => r.json());

    document.querySelector('#cart-count').textContent = itemCount;
    document.querySelector('#cart-total').textContent = formattedDisplayTotal;
}
```

### 3. Load Full Cart with Availability, Update Quantity & Remove Item

All basket mutation endpoints (`add`, `update`, `DELETE`, `clear`) return a compact summary (`BasketOperationResultDto`). Whenever you need updated line items, display-currency totals, and per-item stock/shipping checks, follow a mutation with `GET /basket?includeAvailability=true`:

```javascript
async function loadBasket() {
    return fetch('/api/merchello/storefront/basket?includeAvailability=true')
        .then(r => r.json());
    // Returns StorefrontBasketDto: items[], displaySubTotal, formattedDisplayTotal,
    // allItemsAvailable, itemAvailability: { [lineItemId]: { canShipToLocation, hasStock, message } }
}

async function updateQuantity(lineItemId, quantity) {
    await fetch('/api/merchello/storefront/basket/update', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ lineItemId, quantity }) // quantity <= 0 removes that row
    });
    return loadBasket();
}

async function removeItem(lineItemId) {
    // Also removes linked add-on and product discount line items
    await fetch(`/api/merchello/storefront/basket/${lineItemId}`, { method: 'DELETE' });
    return loadBasket();
}

async function clearBasket() {
    await fetch('/api/merchello/storefront/basket/clear', { method: 'POST' });
    return loadBasket();
}
```

!!! tip "Use `DELETE /basket/{lineItemId}` instead of quantity `0` for product removals"
    `DELETE /basket/{lineItemId}` automatically cleans up linked add-on line items and product-scoped discounts attached to the removed item.

### 4. Estimated Shipping on the Cart Page (`GET /basket/estimated-shipping`)

Show a pre-checkout shipping estimate without writing to checkout session state. Merchello picks the cheapest option per warehouse group and returns the recalculated `formattedDisplayTotal` directly:

```javascript
async function estimateShipping(countryCode = '', regionCode = '') {
    const params = new URLSearchParams();
    if (countryCode) params.set('countryCode', countryCode);
    if (regionCode) params.set('regionCode', regionCode);

    const data = await fetch(`/api/merchello/storefront/basket/estimated-shipping?${params}`)
        .then(r => r.json());

    if (!data.success) {
        return { error: data.message }; // Soft failure (HTTP 200), e.g. "Basket is empty"
    }

    // Use data.formattedDisplayTotal directly rather than adding shipping in JS
    return {
        shipping: data.formattedDisplayEstimatedShipping,
        tax: data.formattedDisplayTax,
        total: data.formattedDisplayTotal,
        groupCount: data.groupCount
    };
}
```

## Endpoint & Status Code Quick Reference

Base path: `/api/merchello/storefront`

| Method | Endpoint | Purpose |
|--------|----------|---------|
| `GET` | `/basket` | Full basket DTO (`?includeAvailability=true&countryCode=&regionCode=`) |
| `GET` | `/basket/count` | Lightweight `{ itemCount, total, formattedTotal }` summary |
| `POST` | `/basket/add` | Add product variant + optional add-ons (`400` on validation/stock error) |
| `POST` | `/basket/update` | Change line item quantity |
| `DELETE` | `/basket/{lineItemId}` | Remove line item plus linked add-ons/discounts |
| `POST` | `/basket/clear` | Delete the current basket |
| `GET` | `/basket/availability` | Per-item stock & region availability for the basket |
| `GET` | `/basket/estimated-shipping` | Cheapest shipping estimate + recalculated totals (soft errors return `200` with `success: false`) |

!!! note "Cross-origin / headless SPAs"
    If your frontend runs on a different origin from Umbraco, configure CORS with credentials enabled, set `"Merchello:Cookies": { "SameSite": "None" }` in `appsettings.json`, and pass `credentials: 'include'` on `fetch()` calls so the `MerchBasketId` and storefront preference cookies are sent and stored. See the [Headless & SPA Guide](../getting-started/headless-spa-guide.md).

For complete JSON schemas (including country, currency, upsells, and saved payment method endpoints), see the [Storefront API Reference](../api/storefront-api.md).

## Next Steps

- [Checkout Flow](../checkout/checkout-flow.md) — link shoppers to `/checkout` or build a custom headless checkout
- [Basket Service (C#)](./basket-service.md) — server-side `ICheckoutService` usage and login merging
- [Storefront API Reference](../api/storefront-api.md) — full request/response DTO schemas
