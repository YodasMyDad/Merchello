---
title: Drop-In Storefront Widgets & Account Portal
description: Zero-CDN self-hosted web components for Mini-Cart, Customer Account Portal, and Checkout—working across Razor, React, Vue, Next.js, and static sites.
---

# Drop-In Storefront Widgets &amp; Account Portal

Merchello ships **self-hosted, zero-CDN web components** at stable unhashed URLs—working across Umbraco Razor views, Next.js, Vue, Astro, or plain HTML without updating `<script>` tags after upgrades.

```mermaid
flowchart LR
    MC["&lt;merchello-mini-cart&gt;\n/App_Plugins/Merchello/js/storefront/mini-cart.js"] --> BasketAPI["/api/merchello/storefront/basket/*"]
    AP["&lt;merchello-account-portal&gt;\n/App_Plugins/Merchello/js/storefront/account-portal.js"] --> AccountAPI["/api/merchello/account/*\n(Umbraco Member Auth)"]
    CHK["&lt;merchello-checkout&gt;\n/checkout"] --> CheckoutAPI["/api/merchello/checkout/*"]
    BasketAPI --> StoreCtx["IStoreContext\n(Store, Market, Currency, Culture)"]
    AccountAPI --> StoreCtx
    CheckoutAPI --> StoreCtx
```

## Stable Bundle URLs

| Component | Script URL | Purpose |
|-----------|------------|---------|
| **`<merchello-mini-cart>`** | `/App_Plugins/Merchello/js/storefront/mini-cart.js` | Header cart badge + slide-over drawer with live quantity updates, removal, free-shipping progress, and checkout link |
| **`<merchello-account-portal>`** | `/App_Plugins/Merchello/js/storefront/account-portal.js` | Member-authenticated self-service portal: Orders + Reorder, Subscriptions (pause/resume/cancel/portal), Address Book CRUD, Profile, Saved Cards, Digital Downloads, Gift Card Balance |
| **Built-In `/checkout`** | `/App_Plugins/Merchello/js/checkout/checkout-app.js` | Single-page checkout with `$0` free orders, split-tender gift cards, payment fees, mixed subscriptions, express wallets, and Razor slots |

## Setup & Cross-Origin Configuration

1. Configure brand colors, fonts, logo, and checkout terms in **Merchello → Settings → Checkout**.
2. Enable **Umbraco Member Login** for `<merchello-account-portal>`, digital downloads, and subscriptions.
3. For cross-origin SPAs, configure `Merchello:Cookies` (`SameSite`, `Domain`, `Path`) and CORS in `appsettings.json`, and pass `credentials="include"` on `<merchello-mini-cart>` and `<merchello-account-portal>`.
4. Strings resolve automatically via `ICheckoutLocalizationService` (Umbraco Dictionary keys with built-in English defaults) matching the active culture.

## Drop-In Usage

```html
<!-- Mini-Cart -->
<script type="module" src="/App_Plugins/Merchello/js/storefront/mini-cart.js"></script>
<merchello-mini-cart api-base="/api/merchello/storefront" checkout-url="/checkout" credentials="same-origin"></merchello-mini-cart>

<!-- Customer Account Portal -->
<script type="module" src="/App_Plugins/Merchello/js/storefront/account-portal.js"></script>
<merchello-account-portal api-base="/api/merchello/account" login-url="/login" checkout-url="/checkout" credentials="same-origin"></merchello-account-portal>
```

Notify the mini-cart after custom Add-to-Bag calls:

```javascript
window.dispatchEvent(new CustomEvent("merchello:cart-updated"));
```

### Multi-Store Usage

Both `<merchello-mini-cart>` and `<merchello-account-portal>` automatically read `<meta name="merchello-store">`, `window.merchelloStore.storeKey`, or `?storeId=` and send `X-Merchello-Store` on every API request. You can also pass `store-key` explicitly (useful when embedding across path-prefix or headless storefronts):

```html
<merchello-mini-cart store-key="uk" checkout-url="/uk/checkout" credentials="include"></merchello-mini-cart>
<merchello-account-portal store-key="uk" login-url="/uk/login" checkout-url="/uk/checkout" credentials="include"></merchello-account-portal>
```

See [Multi-Store Storefront, Routing &amp; Checkout](../global-commerce/multi-store-storefront.md).

## Account Portal REST Endpoints (`/api/merchello/account`)

All routes enforce authenticated Umbraco Member identity (`401` JSON when unauthenticated) and strict customer-ownership checks (`IsAnonymized == false`, `CustomerId` isolation):

- **Profile:** `GET /profile`, `PUT /profile`
- **Orders:** `GET /orders`, `GET /orders/{id}`, `POST /orders/{id}/reorder`
- **Addresses:** `GET /addresses`, `POST /addresses`, `PUT /addresses/{id}`, `POST /addresses/{id}/set-default`, `DELETE /addresses/{id}`
- **Downloads & Cards:** `GET /downloads`, `GET /payment-methods`
- **Gift Cards:** `GET /gift-cards` *(anonymous checkout balance check: `POST /api/merchello/checkout/gift-cards/check-balance`)*
- **Subscriptions:** `GET /subscriptions`, `POST /subscriptions/{id}/pause`, `POST /subscriptions/{id}/resume`, `POST /subscriptions/{id}/cancel`, `POST /subscriptions/{id}/portal`

## Related Guides

- [Storefront & Basket REST API](../api/storefront-api.md) · [Headless &amp; SPA Guide](../getting-started/headless-spa-guide.md)
- [Checkout Flow, Session &amp; Authentication](../checkout/checkout-flow.md) · [Subscriptions](../products/subscriptions.md) · [Gift Cards](../products/gift-cards.md)
