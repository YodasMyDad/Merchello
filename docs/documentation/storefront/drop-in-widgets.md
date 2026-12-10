---
title: Account Portal & Drop-In Checkout
description: Member-authenticated Customer Account Portal REST endpoints and drop-in web components for Umbraco Razor, Next.js, Vue, Astro, and static storefronts.
---

# Account Portal &amp; Drop-In Storefront Widgets

Merchello ships **9 self-hosted, zero-CDN web components** at stable unhashed URLs under `/App_Plugins/Merchello/js/storefront/` **plus 12 customizable RCL Razor widgets** — working across Umbraco Razor views, Next.js, Vue, Astro, or plain HTML without updating `<script>` tags after upgrades.

!!! tip "Full Widgets Documentation"
    For the full catalog of Web Components (`<merchello-mini-cart>`, `<merchello-add-to-cart>`, `<merchello-country-switcher>`, `<merchello-product-search>`, `<merchello-product-grid>`, `<merchello-upsells>`, `<merchello-product-availability>`, `<merchello-gift-card-balance>`, `<merchello-account-portal>`) and customizable Razor ViewComponents (`<merchello-storefront-head />`, `<merchello-price />`, `<merchello-product-card />`, `<merchello-products />`), see the dedicated **[Widgets Guide](../widgets/index.md)**.

```mermaid
flowchart LR
    Head["&lt;merchello-storefront-head /&gt;<br/>/App_Plugins/Merchello/js/storefront/widgets.js"] --> WC["9 Web Components (&lt;merchello-*&gt;)"]
    WC --> StoreAPI["/api/merchello/storefront/*<br/>&amp; /catalog/* &amp; /upsells/*"]
    AP["&lt;merchello-account-portal&gt;<br/>/App_Plugins/Merchello/js/storefront/account-portal.js"] --> AccountAPI["/api/merchello/account/*<br/>(Umbraco Member Auth)"]
    CHK["&lt;merchello-checkout&gt;<br/>/checkout"] --> CheckoutAPI["/api/merchello/checkout/*"]
    StoreAPI --> StoreCtx["IStoreContext<br/>(Store, Market, Currency, Culture)"]
    AccountAPI --> StoreCtx
    CheckoutAPI --> StoreCtx
```

## Stable Bundle URLs

| Component | Script URL | Purpose |
|-----------|------------|---------|
| **All-in-One Bundle** | `/App_Plugins/Merchello/js/storefront/widgets.js` | Registers all 9 storefront web components in one `<script type="module">` tag |
| **`<merchello-mini-cart>`** | `/App_Plugins/Merchello/js/storefront/mini-cart.js` | Header cart badge + slide-over drawer with thumbnails, live quantity updates, promo codes, free-shipping progress, and checkout/basket links |
| **`<merchello-account-portal>`** | `/App_Plugins/Merchello/js/storefront/account-portal.js` | Member-authenticated self-service portal: Orders + Reorder, Subscriptions (pause/resume/cancel/portal), Address Book CRUD, Profile, Saved Cards, Digital Downloads, Gift Card Balance |
| **Additional Widgets** | `add-to-cart.js`, `country-switcher.js`, `product-search.js`, `product-grid.js`, `upsells.js`, `product-availability.js`, `gift-card-balance.js` | See [Web Components Reference](../widgets/web-components.md) |
| **Built-In `/checkout`** | `/App_Plugins/Merchello/js/checkout/checkout-app.js` | Single-page checkout with `$0` free orders, split-tender gift cards, payment fees, mixed subscriptions, express wallets, and Razor slots |

## Setup &amp; Cross-Origin Configuration

1. Configure brand colors, fonts, logo, and checkout terms in **Merchello → Settings → Checkout**.
2. Enable **Umbraco Member Login** for `<merchello-account-portal>`, digital downloads, and subscriptions.
3. For cross-origin SPAs, configure `Merchello:Cookies` (`SameSite`, `Domain`, `Path`) and CORS in `appsettings.json`, and pass `credentials="include"` on Merchello web components.
4. Strings and text direction resolve automatically via `ICheckoutLocalizationService` (Umbraco Dictionary `Merchello.*` overrides + built-in 100%-parity bundles for all **28 Umbraco v17 languages** with automatic RTL `dir="rtl"` for `ar`/`he`), or via an explicit `culture="..."` attribute on any widget.

## Drop-In Usage

```html
<!-- Load all widgets in one tag (or individual *.js files) -->
<script type="module" src="/App_Plugins/Merchello/js/storefront/widgets.js"></script>

<merchello-mini-cart api-base="/api/merchello/storefront" checkout-url="/checkout" credentials="same-origin"></merchello-mini-cart>
<merchello-account-portal api-base="/api/merchello/account" login-url="/login" checkout-url="/checkout" credentials="same-origin"></merchello-account-portal>
```

Notify widgets after custom Add-to-Bag calls:

```javascript
window.dispatchEvent(new CustomEvent("merchello:cart-updated"));
window.dispatchEvent(new CustomEvent("merchello:open-cart"));
```

### Multi-Store Usage

All storefront web components automatically read `store-key`, `window.merchelloStore.storeKey`, `<meta name="merchello-store">`, or `?storeId=` and send `X-Merchello-Store` on every API request:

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
- **Downloads &amp; Cards:** `GET /downloads`, `GET /payment-methods`
- **Gift Cards:** `GET /gift-cards` *(anonymous checkout balance check: `POST /api/merchello/checkout/gift-cards/check-balance`)*
- **Subscriptions:** `GET /subscriptions`, `POST /subscriptions/{id}/pause`, `POST /subscriptions/{id}/resume`, `POST /subscriptions/{id}/cancel`, `POST /subscriptions/{id}/portal`

## Related Guides

- [Widgets Overview](../widgets/index.md) · [Web Components Reference](../widgets/web-components.md) · [Customizable Razor Widgets](../widgets/razor-widgets.md) · [Styling &amp; Recipes](../widgets/recipes-and-styling.md)
- [Storefront &amp; Basket REST API](../api/storefront-api.md) · [Headless &amp; SPA Guide](../getting-started/headless-spa-guide.md)
- [Checkout Flow, Session &amp; Authentication](../checkout/checkout-flow.md) · [Subscriptions](../products/subscriptions.md) · [Gift Cards](../products/gift-cards.md)
