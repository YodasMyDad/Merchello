---
title: Storefront Widgets Overview
description: Drop-in Web Components and customizable Razor ViewComponents to add carts, search, product grids, pricing, upsells, gift cards, and account portals to any Umbraco or headless site.
---

# Storefront Widgets

Merchello ships **two complementary widget layers** so you can add enterprise ecommerce to an existing Umbraco site — or a headless SPA — in minutes without rebuilding storefront plumbing:

1. **Drop-In Web Components (`<merchello-*>`)** — zero-CDN, self-hosted Lit elements served at stable unhashed URLs under `/App_Plugins/Merchello/js/storefront/` (**13 Web Components** shipped across **14 JS bundles**, including the all-in-one `widgets.js`). Copy and paste plain HTML into Umbraco Razor views, Next.js, Vue, Astro, or static pages.
2. **Customizable Razor Widgets (`Merchello*` ViewComponents & TagHelpers)** — **17 server-side Razor ViewComponents** and **8 ergonomic TagHelpers** (**30 widgets** total across both layers) shipped inside `Umbraco.Community.Merchello`. Drop any `.cshtml` override into `~/Views/Shared/Merchello/Widgets/` to own 100% of the HTML and CSS while Merchello handles multi-store routing, gross/net tax, multi-currency conversion, and Umbraco Media resolution.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">https://your-store.com/</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Drop-In Mini-Cart Slide-Over Drawer](../assets/screenshots/storefront-mini-cart-drawer.png){ loading=lazy }

<figcaption><strong><code>&lt;merchello-mini-cart&gt;</code>:</strong> Zero-CDN slide-over cart drawer with thumbnails, quantity controls, discount codes, and checkout handoff.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">https://your-store.com/</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Drop-In Live Product Search Autocomplete](../assets/screenshots/storefront-product-search.png){ loading=lazy }

<figcaption><strong><code>&lt;merchello-product-search&gt;</code>:</strong> Live debounced autocomplete with suggestion chips, thumbnails, live display prices, and stock badges.</figcaption>
</figure>
</div>

```mermaid
flowchart LR
    Head["merchello-storefront-head\nStorefront Context + widgets.js + widgets.css"] --> WC["13 Web Components (14 JS bundles)\nMini-Cart · Search · Country · Add-to-Cart · Grid · Upsells\nAvailability · Back-in-Stock · Gift Cards · Account\nReviews · Star Rating · Reviews Carousel"]
    Head --> RCL["17 Razor ViewComponents + 8 TagHelpers\nSSR Price · Card · Grid · Review Schema\n+ 12 Pre-Wired Storefront Wrappers"]
    RCL -->|Override .cshtml| Site["~/Views/Shared/Merchello/Widgets/\nYour Custom Tailwind / Bootstrap Markup"]
    WC --> API["/api/merchello/storefront/* · /catalog/* · /account/*"]
    RCL --> Core["IStorefrontContextService · IProductService · ITaxService · IReviewService"]
```

## 60-Second Quickstart (Umbraco Razor)

1. Register Merchello's TagHelpers once in `Views/_ViewImports.cshtml`:

```razor
@using Merchello.Widgets.Models
@addTagHelper *, Merchello
```

2. Add `<merchello-storefront-head />` inside `<head>` of your master layout (for example `Views/Website.cshtml`):

```razor
<head>
    ...
    <merchello-storefront-head />
</head>
```

3. Drop widgets anywhere in your templates:

```razor
<!-- Header utilities -->
@await Component.InvokeAsync("MerchelloProductSearch", new { placeholder = "Search store..." })
@await Component.InvokeAsync("MerchelloCountrySwitcher", new { reloadOnChange = true })
@await Component.InvokeAsync("MerchelloMiniCart", new { triggerLabel = "Basket" })

<!-- Server-rendered product shelf -->
<merchello-products collection-slug="clothing" take="4" show-add-to-cart="true" />
```

!!! tip "Zero manual store wiring"
    `<merchello-storefront-head />` emits `<meta name="merchello-store">`, `window.merchelloStore`, and `window.merchelloCurrency` automatically. Every `<merchello-*>` widget on the page picks up the active store, path prefix (such as `/uk`), and checkout URL without repeating attributes.

## Which Widget Layer Should I Use?

| Need | Best Choice | Why |
|------|-------------|-----|
| Interactive header UI (Mini-Cart drawer, live Search, Country/Currency switcher) | **Web Components** (or Razor wrapper) | Instant client interactivity with zero page reloads or JS framework dependencies |
| SEO-critical product cards, collection grids, and prices | **Razor Widgets** (`<merchello-product-card />`, `<merchello-products />`, `<merchello-price />`) | Full server-side HTML, zero layout shift, Umbraco Media crops, complete markup control |
| Buy button inside a blog post, landing page, or headless frontend | **`<merchello-add-to-cart>`** | One HTML tag with built-in quantity stepper, loading/error states, and cart drawer sync |
| Custom Tailwind / Bootstrap HTML around Merchello pricing & catalog data | **Razor Widget Override** | Copy one `.cshtml` file to `~/Views/Shared/Merchello/Widgets/` and edit freely |
| Headless Next.js / Nuxt / Astro / static HTML site | **Web Components** (`credentials="include"`) | Zero .NET dependency; load `/App_Plugins/Merchello/js/storefront/widgets.js` directly |

## Complete Widget Catalog

Merchello ships **30 widgets** across its two layers: **13 Web Components** (`14` JS bundles including `widgets.js`) and **17 Razor ViewComponents** (with **8 ergonomic TagHelpers**).

| Capability | Web Component | Razor ViewComponent / TagHelper |
|------------|---------------|----------------------------------|
| Storefront head bootstrap | — *(manual `<script>`)* | `<merchello-storefront-head />` / `MerchelloStorefrontHead` |
| Tax-aware multi-currency price | — *(returned by API)* | `<merchello-price product="p" />` / `MerchelloPrice` |
| Product card | — *(inside `<merchello-product-grid>`)* | `<merchello-product-card product="p" />` / `MerchelloProductCard` |
| Product grid / collection shelf | `<merchello-product-grid>` | `<merchello-products collection-slug="..." />` / `MerchelloProductGrid` |
| Slide-over mini-cart drawer | `<merchello-mini-cart>` | `MerchelloMiniCart` |
| One-click add to cart | `<merchello-add-to-cart>` | `MerchelloAddToCart` |
| Country & currency switcher | `<merchello-country-switcher>` | `MerchelloCountrySwitcher` |
| Live product search & autocomplete | `<merchello-product-search>` | `MerchelloProductSearch` |
| Product & basket upsells | `<merchello-upsells>` | `MerchelloUpsells` |
| Stock & shipping availability badge | `<merchello-product-availability>` | `MerchelloProductAvailability` |
| Back-in-stock waitlist ("Notify Me") | `<merchello-back-in-stock>` | `MerchelloBackInStock` |
| Gift card balance lookup | `<merchello-gift-card-balance>` | `MerchelloGiftCardBalance` |
| Customer account portal | `<merchello-account-portal>` | `MerchelloAccountPortal` |
| Product reviews section | `<merchello-product-reviews>` | `<merchello-product-reviews />` / `MerchelloProductReviews` |
| Compact star rating badge | `<merchello-star-rating>` | `<merchello-star-rating />` / `MerchelloStarRating` |
| Storewide verified reviews carousel | `<merchello-reviews-carousel>` | `<merchello-reviews-carousel />` / `MerchelloReviewsCarousel` |
| Schema.org review JSON-LD | — *(SSR only)* | `<merchello-review-schema />` / `MerchelloReviewSchema` |

## Cross-Widget Event Bus

All Merchello widgets coordinate automatically through standard browser `CustomEvent`s on `window`:

| Event Name | Fired By | Reacted To By |
|------------|----------|---------------|
| `merchello:cart-updated` | `<merchello-add-to-cart>`, `<merchello-mini-cart>`, `<merchello-product-grid>`, `<merchello-upsells>`, `<merchello-account-portal>` (reorder & sign-out), `<merchello-country-switcher>` (`{ action: "locale" }`), Starter Site Alpine store | `<merchello-mini-cart>`, `<merchello-upsells>`, custom scripts |
| `merchello:open-cart` | `<merchello-add-to-cart>`, `<merchello-product-grid>`, `<merchello-upsells>` (when `open-cart` is enabled) | `<merchello-mini-cart>` (opens slide-over drawer) |
| `merchello:country-changed` | `<merchello-country-switcher>` | `<merchello-mini-cart>`, `<merchello-product-search>`, `<merchello-product-grid>`, `<merchello-upsells>`, `<merchello-product-availability>`, `<merchello-back-in-stock>` |
| `merchello:currency-changed` | `<merchello-country-switcher>` | `<merchello-mini-cart>`, `<merchello-product-search>`, `<merchello-product-grid>`, `<merchello-upsells>` |
| `merchello:back-in-stock-subscribed` | `<merchello-back-in-stock>` (`detail: { productId, alreadySubscribed }`) | Custom analytics / storefront scripts |

Triggering widget updates from your own custom JavaScript takes one line:

```javascript
window.dispatchEvent(new CustomEvent("merchello:cart-updated"));
window.dispatchEvent(new CustomEvent("merchello:open-cart"));
```

## Next Steps

- [Web Components Reference](web-components.md) — attributes, script URLs, and copy-paste HTML for all 13 `<merchello-*>` elements
- [Customizable Razor Widgets](razor-widgets.md) — all 17 ViewComponents, 8 TagHelpers, and overriding `.cshtml` templates
- [Styling & Copy-Paste Recipes](recipes-and-styling.md) — CSS variables, `::part()` theming, Tailwind/Bootstrap examples, and full page recipes
- [Product Reviews](../products/product-reviews.md) — native reviews moderation, photo uploads, verified buyers, and rich snippets
