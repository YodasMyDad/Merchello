---
title: Styling & Copy-Paste Recipes
description: Theme Merchello widgets with CSS custom properties and Shadow DOM ::part() selectors, plus copy-paste recipes for headers, landing pages, accounts, and gift cards.
---

# Styling & Copy-Paste Recipes

Both Merchello's Web Components and Razor Widgets share the same `--merchello-*` CSS custom property vocabulary so you can match your brand palette in a few lines of CSS.

## 1. Design Tokens (`--merchello-*`)

Set these variables on `:root` (or on any container / individual widget):

```css
:root {
  --merchello-font: "Inter", system-ui, -apple-system, sans-serif;
  --merchello-bg: #ffffff;
  --merchello-surface-subtle: #f3f4f6;
  --merchello-ink: #111827;
  --merchello-muted: #6b7280;
  --merchello-border: #e5e7eb;
  --merchello-border-subtle: #f3f4f6;
  --merchello-accent: #111827;
  --merchello-accent-contrast: #ffffff;
  --merchello-sale: #b91c1c;
  --merchello-success: #0f6d43;
  --merchello-danger: #b91c1c;
  --merchello-info: #1d4ed8;
  --merchello-warning: #b45309;
  --merchello-star-color: #f59e0b;
  --merchello-star-empty: #d1d5db;
  --merchello-radius: 10px;
  --merchello-radius-pill: 9999px;
  --merchello-grid-gap: 1.25rem;
}
```

### Targeting Shadow DOM Elements with `::part()`

Need finer styling inside a web component? Every element exposes named `part` hooks:

```css
/* Style the Mini-Cart trigger button like a site pill */
merchello-mini-cart::part(trigger) {
  border-radius: 999px;
  padding: 0.5rem 1rem;
  border-color: #d6d3d1;
}

merchello-mini-cart::part(checkout-button) {
  background: #0f766e;
}

/* Match Product Search input to your header */
merchello-product-search::part(form) {
  background: #f5f5f4;
  border-color: transparent;
}

/* Customize Add to Cart buttons inside editorial cards */
merchello-add-to-cart::part(button) {
  text-transform: uppercase;
  letter-spacing: 0.04em;
}
```

### Opt-In Razor Widget Stylesheet

`<merchello-storefront-head />` loads `/App_Plugins/Merchello/css/widgets.css` by default — a tiny, dependency-free stylesheet for `.merchello-price`, `.merchello-product-card`, and `.merchello-product-grid`. Default `--merchello-*` tokens are wrapped in zero-specificity `:where(:root)` so your `:root` theme overrides always win regardless of stylesheet order. If your site uses Tailwind or Bootstrap overrides, set `include-styles="false"`:

```razor
<merchello-storefront-head include-styles="false" />
```

---

## 2. Copy-Paste Recipes

### Recipe A: Add Ecommerce to an Existing Umbraco Site in 5 Minutes

**1. `Views/_ViewImports.cshtml`**

```razor
@using Merchello.Widgets.Models
@addTagHelper *, Merchello
```

**2. Master Layout (`Views/Master.cshtml`)**

```razor
<!doctype html>
<html lang="en">
<head>
    <meta charset="utf-8" />
    <meta name="viewport" content="width=device-width, initial-scale=1" />
    <title>@Model.Name</title>
    <merchello-storefront-head />
</head>
<body>
    <header style="display:flex; align-items:center; gap:1rem; padding:1rem 2rem; border-bottom:1px solid #e5e7eb;">
        <a href="/" style="font-weight:700; text-decoration:none; color:inherit;">My Shop</a>
        <div style="flex:1; max-width:360px; margin-left:auto;">
            @await Component.InvokeAsync("MerchelloProductSearch", new { placeholder = "Search catalog..." })
        </div>
        @await Component.InvokeAsync("MerchelloCountrySwitcher", new { reloadOnChange = true })
        @await Component.InvokeAsync("MerchelloMiniCart", new { triggerLabel = "Bag", freeShippingThreshold = 75m })
    </header>

    <main style="max-width:1200px; margin:2rem auto; padding:0 1.5rem;">
        @RenderBody()
    </main>
</body>
</html>
```

**3. Homepage (`Views/Home.cshtml`)**

```razor
<h1>Featured Collection</h1>
<merchello-products best-sellers="true" take="8" columns="4" show-add-to-cart="true" />
```

That's it — you have live search, country/currency switching, multi-currency tax-aware product cards, quick add-to-cart, a slide-over cart drawer with free-shipping progress, and Merchello's built-in `/checkout`.

---

### Recipe B: Shoppable Blog Post / Block Grid Item

Drop a buy button + live stock pill inside any Umbraco Block List, Block Grid, or article template:

```razor
@* Assuming a Merchello Product Picker property returning a Product *@
@if (featuredProduct != null)
{
    <aside style="display:grid; gap:0.75rem; padding:1.25rem; border:1px solid #e5e7eb; border-radius:12px;">
        <h3>@featuredProduct.ProductRoot?.RootName</h3>
        <merchello-price product="featuredProduct" />
        @await Component.InvokeAsync("MerchelloProductAvailability", new { product = featuredProduct })
        @await Component.InvokeAsync("MerchelloAddToCart", new { product = featuredProduct, showQuantity = true })
    </aside>
}
```

---

### Recipe C: Customer Account Page & Gift Card Balance Page

Create two standard Umbraco pages (`Account` and `Gift Cards`) and drop a single line in each template:

```razor
@* Views/Account.cshtml *@
<h1>My Account</h1>
@await Component.InvokeAsync("MerchelloAccountPortal", new { loginUrl = "/login" })
```

```razor
@* Views/GiftCards.cshtml *@
<h1>Gift Cards</h1>
@await Component.InvokeAsync("MerchelloGiftCardBalance", new { heading = "Check Your Balance" })
```

---

### Recipe D: Static HTML / Headless Frontend (Next.js, Astro, Plain HTML)

No Razor required — load `widgets.js` from your Merchello origin with `credentials="include"` (after enabling CORS and `Merchello:Cookies` in `appsettings.json`):

```html
<script type="module" src="https://shop.example.com/App_Plugins/Merchello/js/storefront/widgets.js"></script>

<merchello-product-search
  api-base="https://shop.example.com/api/merchello/storefront/catalog"
  store-key="uk"
  credentials="include">
</merchello-product-search>

<merchello-product-grid
  api-base="https://shop.example.com/api/merchello/storefront/catalog"
  storefront-api-base="https://shop.example.com/api/merchello/storefront"
  collection-slug="clothing"
  store-key="uk"
  credentials="include">
</merchello-product-grid>

<merchello-mini-cart
  api-base="https://shop.example.com/api/merchello/storefront"
  checkout-url="https://shop.example.com/uk/checkout"
  store-key="uk"
  credentials="include">
</merchello-mini-cart>
```

---

### Recipe E: Product Detail Page — Reviews, Star Rating, Back-in-Stock & JSON-LD Schema

Combine Merchello's review widgets, waitlist capture, and zero-JS JSON-LD rich snippets on any product page (see [Product Reviews](../products/product-reviews.md)):

```razor
@* Product title block *@
<h1>@Model.ProductRoot.RootName</h1>
<merchello-star-rating product-root-id="Model.ProductRoot.Id" scroll-to="#reviews" />

@* Stock pill + automatic out-of-stock "Notify Me" form *@
@await Component.InvokeAsync("MerchelloProductAvailability", new { product = Model.SelectedVariant })
@await Component.InvokeAsync("MerchelloBackInStock", new { product = Model.SelectedVariant })

@* Full reviews section with histogram, photo lightbox, filters, and submission form *@
<section id="reviews" style="margin-top: 3rem;">
    <merchello-product-reviews
        product-root-id="Model.ProductRoot.Id"
        product-id="Model.SelectedVariant.Id"
        page-size="10" />
</section>

@* Server-side Schema.org AggregateRating + top Review JSON-LD *@
<merchello-review-schema
    product-root-id="Model.ProductRoot.Id"
    product-name="@Model.ProductRoot.RootName"
    product-url="@($"{Context.Request.Scheme}://{Context.Request.Host}{Context.Request.Path}")"
    sku="@Model.SelectedVariant.Sku"
    max-reviews="5" />
```

And on your homepage or landing page, showcase top verified reviews across the entire store:

```razor
<merchello-reviews-carousel count="6" min-rating="4" heading="Verified Customer Reviews" />
```
