---
title: Drop-In Storefront Widgets & Account Portal
description: Zero-CDN self-hosted web components for Mini-Cart, Customer Account Portal, and Checkout—working across Razor, React, Vue, Next.js, and static sites.
---

# Drop-In Storefront Widgets &amp; Account Portal

Building a slide-out cart drawer and a full self-service customer portal (order history, one-click reorder, address book CRUD, saved payment methods, digital downloads, gift card balances, and subscription management) typically burns weeks of frontend work on every project.

Merchello ships **self-hosted, zero-CDN web components** at stable unhashed URLs—so whether your storefront runs on Umbraco Razor views, Next.js, Vue, Astro, or plain HTML, you can drop in a fully themed shopping experience with two tags.

## How Drop-In Widgets Talk to Merchello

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

All storefront widget assets are built cleanly without content hashes so you never have to update `<script>` tags after upgrading Merchello:

| Component | Script URL | Purpose |
| --- | --- | --- |
| **`<merchello-mini-cart>`** | `/App_Plugins/Merchello/js/storefront/mini-cart.js` | Header cart badge + slide-over drawer with live quantity updates, line removal, free-shipping progress, and checkout link |
| **`<merchello-account-portal>`** | `/App_Plugins/Merchello/js/storefront/account-portal.js` | Member-authenticated self-service portal: Orders + Reorder, Subscriptions (pause/resume/cancel), Address Book CRUD, Profile, Saved Cards, Digital Downloads, Gift Card Balance |
| **Built-In `/checkout`** | `/App_Plugins/Merchello/js/checkout/checkout-app.js` | Single-page checkout with `$0` free orders, split-tender gift cards, payment fees, mixed subscriptions, express wallets, and Razor slots |

## Merchant Setup (Backoffice First)

1. Open **Merchello &gt; Settings &gt; Checkout** to configure your brand colors, fonts, logo, and checkout terms—these visual tokens flow seamlessly into `/checkout`.
2. Ensure **Umbraco Member Login** is configured on your site if customers will use `<merchello-account-portal>`, digital downloads, or recurring subscriptions.
3. For cross-origin headless frontends (e.g., Next.js on `shop.example.com` calling Umbraco on `api.example.com`), configure `Merchello:Cookies` (`SameSite`, `Domain`, `Path`) and CORS in `appsettings.json`, and pass `credentials="include"` on `<merchello-mini-cart>` and `<merchello-account-portal>`.

!!! tip "Localized Automatically"
    All checkout and storefront widget strings resolve through `ICheckoutLocalizationService` (backed by Umbraco Dictionary keys with built-in English defaults), automatically matching the visitor's active culture.

## Developer Customization (HTML / Razor / SPA)

### 1. Drop In `<merchello-mini-cart>`

```html
<script type="module" src="/App_Plugins/Merchello/js/storefront/mini-cart.js"></script>

<merchello-mini-cart
  api-base="/api/merchello/storefront"
  checkout-url="/checkout"
  credentials="same-origin">
</merchello-mini-cart>
```

Notify the mini-cart whenever your custom "Add to Bag" button updates the basket:

```javascript
window.dispatchEvent(new CustomEvent("merchello:cart-updated"));
```

### 2. Drop In `<merchello-account-portal>`

```html
<script type="module" src="/App_Plugins/Merchello/js/storefront/account-portal.js"></script>

<merchello-account-portal
  api-base="/api/merchello/account"
  login-url="/login"
  checkout-url="/checkout"
  credentials="same-origin">
</merchello-account-portal>
```

### 3. Customer Account Portal REST Endpoints

All endpoints under `/api/merchello/account/*` enforce authenticated Umbraco Member identity and strict customer-ownership checks:

- `GET /api/merchello/account/profile` &amp; `PUT /api/merchello/account/profile`
- `GET /api/merchello/account/orders`, `GET /api/merchello/account/orders/{id}`, `POST /api/merchello/account/orders/{id}/reorder`
- `GET /api/merchello/account/addresses`, `POST /api/merchello/account/addresses`, `PUT /api/merchello/account/addresses/{id}`, `POST /api/merchello/account/addresses/{id}/set-default`, `DELETE /api/merchello/account/addresses/{id}`
- `GET /api/merchello/account/downloads`
- `GET /api/merchello/account/payment-methods`
- `GET /api/merchello/account/gift-cards` *(and anonymous checkout balance lookup via `POST /api/merchello/checkout/gift-cards/check-balance`)*
- `GET /api/merchello/account/subscriptions`, `POST .../pause`, `POST .../resume`, `POST .../cancel`, `POST .../portal`

## Related Guides

- [Headless &amp; SPA Guide](../getting-started/headless-spa-guide.md)
- [Checkout Flow](../checkout/checkout-flow.md)
- [Subscriptions](../products/subscriptions.md)
- [Gift Cards](../products/gift-cards.md)
