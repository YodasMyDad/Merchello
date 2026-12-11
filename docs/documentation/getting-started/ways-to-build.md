---
title: Choose Your Storefront Approach
description: Compare the 5 ways to build a storefront with Merchello—Starter Site template, Drop-In Widgets, Custom Razor & MVC, Headless SPA / Jamstack, and Multi-Channel / Multi-Store—so you pick the fastest path for your team.
---

# Choose Your Storefront Approach

<p class="merch-lead">
  Merchello never forces a single frontend architecture. Whether you want a working store in five minutes, drop-in widgets on an existing Umbraco marketing site, bespoke Razor templates, or a Next.js / Nuxt / Astro headless frontend, every approach shares the exact same commerce engine, pricing math, checkout, and Backoffice.
</p>

## Decision Flowchart

```mermaid
flowchart TD
    Start["What are you building?"] --> Q1{"Brand-new Umbraco<br/>ecommerce site?"}
    Q1 -- Yes --> A1["1. Starter Site Template<br/>Working store in 5 min<br/>(customize Razor + Widgets)"]
    Q1 -- No --> Q2{"Existing Umbraco Razor site<br/>or Headless SPA?"}
    Q2 -- "Existing Umbraco Razor" --> Q3{"Fastest integration or<br/>100% bespoke templates?"}
    Q3 -- "Fastest (hours, not weeks)" --> A2["2. Drop-In Widgets + /checkout<br/>9 Web Components + 12 overridable<br/>Razor Widgets"]
    Q3 -- "Full HTML/CSS control" --> A3["3. Custom Razor &amp; MVC<br/>ProductContentFinder + RenderControllers<br/>+ Razor Widget overrides"]
    Q2 -- "Next.js / Nuxt / Astro / Mobile" --> A4["4. Headless / SPA<br/>Public Catalog &amp; Search API +<br/>Checkout API or &lt;merchello-*&gt; Widgets"]
    A1 --> Scale["Scale Anytime Without Rewriting:<br/>Multi-Store · Markets · 28 Languages · B2B · Subscriptions · UCP"]
    A2 --> Scale
    A3 --> Scale
    A4 --> Scale
```

## Five Ways to Build — Side-by-Side

| Approach | Time to First Order | Frontend Stack | Markup Control | Built-In `/checkout`? | Best For |
| --- | --- | --- | --- | --- | --- |
| **1. Starter Site Template** | **~5 minutes** | Umbraco Razor + Built-In Widgets + Bootstrap/Alpine | Full (you own the project) | Yes | New stores, agency accelerators, demos, learning Merchello patterns |
| **2. Drop-In Widgets** | **~15 minutes** | Any Umbraco Razor layout (or plain HTML) | CSS tokens + `::part()` + `.cshtml` overrides | Yes | Adding a shop, cart drawer, search, and account portal to an existing Umbraco site fast |
| **3. Custom Razor &amp; MVC** | **1–3 days** | Umbraco Razor + Tailwind / Bootstrap / HTMX / Alpine | **100% bespoke SSR HTML** | Yes (or custom) | Design-system-driven agency builds with custom editorial + catalog layouts |
| **4. Headless / SPA / Jamstack** | **2–5 days** | Next.js, Nuxt, Astro, React, Vue, Mobile | **100% custom** *(or hybrid `<merchello-*>` widgets)* | Optional (built-in or headless Checkout API) | Decoupled frontend teams, edge-cached storefronts, omnichannel apps |
| **5. Multi-Channel &amp; Agentic** | **Add-on (minutes)** | Google Shopping, OpenAI, UCP `v2026-08-25`, MCP | Protocol-driven | Native UCP &amp; hosted links | Selling via AI shopping agents, Google Auto Discount, and B2B payment links |

!!! tip "Mix and match freely—there is zero lock-in"
    Most real-world Umbraco agencies combine **Approach 2 + Approach 3**: use Merchello's drop-in `<merchello-mini-cart>`, `<merchello-product-search>`, `<merchello-country-switcher>`, `<merchello-account-portal>`, and built-in `/checkout` for complex stateful flows, while writing bespoke Razor templates (or overriding `~/Views/Shared/Merchello/Widgets/*.cshtml`) for editorial hero pages, category grids, and product pages.

---

## Approach 1: Start With the Starter Site Template

**Pick this when:** you are starting a brand-new Umbraco project and want a clean, production-inspired reference storefront immediately instead of wiring controllers, filters, and media from scratch.

```bash
dotnet new install Umbraco.Community.Merchello.StarterSite
dotnet new merchello-starter -n MyStore
cd MyStore && dotnet run --project MyStore.Web
```

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">https://your-store.com/</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Starter Site Homepage](../assets/screenshots/storefront-home.png){ loading=lazy }

<figcaption><strong>Ready Out of the Box:</strong> Editorial hero, category cards, Best Sellers, live Search, Country/Currency Switcher, and slide-over Mini-Cart.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">https://your-store.com/clothing</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Starter Site Faceted Category Page](../assets/screenshots/storefront-category.png){ loading=lazy }

<figcaption><strong>Faceted Merchandising Included:</strong> Tax-aware price range slider, AND/OR color &amp; size facets, search-within-category, and bookmarkable pagination.</figcaption>
</figure>
</div>

**Continue here:** [Installing Merchello](./installation.md) &rarr; [Starter Site Walkthrough](./starter-site-walkthrough.md)

---

## Approach 2: Drop-In Widgets on an Existing Umbraco Site

**Pick this when:** you already have an Umbraco 17, 18, or 19 marketing site and want to add shopping—product shelves, live search, country/currency switching, a slide-over mini-cart drawer, gift card balance lookup, a full customer account portal, and `/checkout`—without writing JavaScript plumbing.

```razor
@* 1. Views/_ViewImports.cshtml *@
@using Merchello.Widgets.Models
@addTagHelper *, Merchello

@* 2. Views/Layout.cshtml <head> *@
<merchello-storefront-head />

@* 3. Header utilities (zero JS required) *@
@await Component.InvokeAsync("MerchelloProductSearch", new { placeholder = "Search store..." })
@await Component.InvokeAsync("MerchelloCountrySwitcher", new { reloadOnChange = true })
@await Component.InvokeAsync("MerchelloMiniCart", new { triggerLabel = "Basket" })

@* 4. Server-rendered product shelf anywhere in your templates *@
<merchello-products collection-slug="featured" take="4" show-add-to-cart="true" />
```

Every widget automatically shares the active store, currency, Gross/Net tax display, and 28-language/RTL translations, and coordinates over a standard browser event bus (`merchello:cart-updated`, `merchello:open-cart`, `merchello:country-changed`). Need custom Tailwind or Bootstrap markup on product cards or prices? Copy one `.cshtml` file into `~/Views/Shared/Merchello/Widgets/` to override it cleanly.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">https://your-store.com/</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Drop-In Mini-Cart Drawer](../assets/screenshots/storefront-mini-cart-drawer.png){ loading=lazy }

<figcaption><strong><code>&lt;merchello-mini-cart&gt;</code>:</strong> Slide-over drawer with live quantity updates, promo codes, free-shipping progress, and checkout handoff.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">https://your-store.com/</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Drop-In Live Product Search](../assets/screenshots/storefront-product-search.png){ loading=lazy }

<figcaption><strong><code>&lt;merchello-product-search&gt;</code>:</strong> Instant autocomplete with prefix chips, thumbnails, live display prices, and stock indicators.</figcaption>
</figure>
</div>

**Continue here:** [Storefront Widgets Overview](../widgets/index.md) &rarr; [Add a Store to an Existing Site](./build-your-store.md) &rarr; [Styling &amp; Recipes](../widgets/recipes-and-styling.md)

---

## Approach 3: Custom Razor &amp; Umbraco MVC

**Pick this when:** your design system demands bespoke server-rendered HTML, complex editorial + commerce storytelling, custom faceted navigation, or Umbraco Element Type enrichments on every product page.

- **Virtual Product Routing (`ProductContentFinder`):** Serves root-level (`/{slug}`) and localized (`/de/produkte/{slug}`) product pages through `~/Views/Products/Default.cshtml` (or per-product `ViewAlias`) with zero Umbraco content-node bloat.
- **Canonical Pricing &amp; Availability:** Render tax-inclusive, multi-currency, Market/Price-List-accurate prices with `<merchello-price product="product" />` or `product.GetDisplayPriceAsync(displayContext, TaxService, CurrencyService)`—never duplicate VAT or FX math by hand.
- **Built-In or Customized Checkout:** Keep Merchello's self-hosted `/checkout` (customized via Backoffice branding, `data-checkout-slot` snippets, or Razor view overrides in `~/Views/Checkout/`) so you inherit all 17 payment gateways, express wallets, gift cards, and subscriptions automatically.

**Continue here:** [Add a Store to an Existing Site (Custom Razor Path)](./build-your-store.md#path-b-full-custom-razor-views-and-rest-apis) &rarr; [Building Product Views](../products/product-views.md) &rarr; [Customizing Checkout Views](../checkout/checkout-razor.md)

---

## Approach 4: Headless SPA &amp; Jamstack (Next.js, Nuxt, Astro, React, Vue)

**Pick this when:** your frontend lives in a separate JavaScript/TypeScript framework or mobile app and talks to Umbraco + Merchello over JSON APIs.

You have **two headless flavors**—and can combine them:

1. **Pure API Headless:** Disable Razor rendering (`EnableCheckout: false`, `EnableProductRendering: false`), generate a typed TypeScript client from the `merchello-storefront` OpenAPI spec (13 public controllers), and consume `/api/merchello/storefront/catalog/*`, `/api/merchello/storefront/*`, `/api/merchello/account/*`, and `/api/merchello/checkout/*` alongside Umbraco's Content Delivery API.
2. **Hybrid Web-Component Headless:** Load `/App_Plugins/Merchello/js/storefront/widgets.js` inside Next.js, Nuxt, Astro, or static HTML and drop in `<merchello-mini-cart credentials="include">`, `<merchello-account-portal credentials="include">`, `<merchello-product-search>`, and `<merchello-gift-card-balance>`—skipping months of cart/account UI engineering.

**Continue here:** [Headless &amp; SPA Guide](./headless-spa-guide.md) &rarr; [Headless Catalog &amp; Search API](../products/product-search.md) &rarr; [Web Components Reference](../widgets/web-components.md)

---

## Approach 5: Scaling Into Complex &amp; Enterprise Commerce

Every storefront architecture above scales cleanly without rewrites as your business grows:

<div class="grid cards" markdown="1">

-   :material-earth:{ .lg .middle .merch-icon } **Multi-Store &amp; Regional Markets**

    ---

    Add UK/EU/US/B2B stores with isolated currencies, domains or `/uk` path prefixes, per-store payment credentials, fixed Price Lists, and 28 languages with RTL.

    [:octicons-arrow-right-24: Multi-Store Overview](../global-commerce/multi-store.md) &middot; [Markets &amp; Price Lists](../global-commerce/markets-and-price-lists.md)

-   :material-handshake-outline:{ .lg .middle .merch-icon } **B2B Wholesale, Subscriptions &amp; Bundles**

    ---

    Send B2B Draft Order quotes with PDF exports and hosted payment links, strip VAT automatically for `TaxExempt` accounts, sell recurring subscriptions across 3 gateways, and build dynamic component bundles.

    [:octicons-arrow-right-24: Draft Orders](../orders/draft-orders-and-quotes.md) &middot; [Subscriptions](../products/subscriptions.md) &middot; [Bundles](../products/bundles.md)

-   :material-shield-lock-outline:{ .lg .middle .merch-icon--emerald } **Governance, Migration &amp; DevOps**

    ---

    Migrate products/customers/orders from Shopify or CSV via DataSync, enforce 18-verb RBAC &amp; Refund Caps, promote zero-secret config with `uSync`/`Deploy`, and run in-memory integration tests.

    [:octicons-arrow-right-24: DataSync](../products/product-import-export.md) &middot; [RBAC](../store-configuration/permissions-and-rbac.md) &middot; [Config Sync](../extending/config-sync-and-devops.md)

-   :material-robot-outline:{ .lg .middle .merch-icon--emerald } **AI, Automation &amp; Agentic Channels**

    ---

    Publish Google/OpenAI feeds + UCP `v2026-08-25` agentic checkout, automate 36 commerce triggers in Umbraco Automate, and let Claude/ChatGPT assist safely via the 91-tool MCP server.

    [:octicons-arrow-right-24: AI &amp; MCP](../ai/index.md) &middot; [Umbraco Automate](../automation/index.md) &middot; [UCP](../ucp/ucp-overview.md)

</div>
