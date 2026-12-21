---
title: Add a Store to an Existing Site
description: Step-by-step developer guide to adding ecommerce to an existing Umbraco 17, 18, or 19 site—choose the 5-minute Drop-In Widgets path or the full Custom Razor & REST path, both wired to built-in /checkout.
---

# Add a Store to an Existing Umbraco Site

<p class="merch-lead" markdown="1">
  Once you have [installed `Umbraco.Community.Merchello`](./installation.md) and called `.AddMerchello()` in `Program.cs`, Merchello already provides the **Backoffice**, **REST APIs**, **30 storefront widgets**, **virtual product routing**, and **built-in `/checkout/*`**.
</p>

Pick your pace below: **Path A (Drop-In Widgets)** turns an existing Umbraco site into a working shop in ~5 minutes with almost zero boilerplate, while **Path B (Custom Razor)** gives you complete server-rendered markup control. *(Building a Next.js / Nuxt / Astro frontend? See [Headless & SPA Guide](./headless-spa-guide.md). Need help deciding? See [Choose Your Storefront Approach](./ways-to-build.md).)*

## Step 1: Prepare Catalog Essentials

In **Merchello**, either run **Install Sample Data** for local dev ([Seed Data](./seed-data.md)) or complete the **Setup Wizard** and create a **Collection** (**Catalog & Marketing → Products → Collections**) plus your first **Product** (**Catalog & Marketing → Products**: name, URL slug like `classic-cotton-tee`, SKU, price, stock, tax group, collection).

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/products</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Backoffice Products Catalog](../assets/screenshots/backoffice-products-list.png){ loading=lazy }

<figcaption><strong>Step 1 Result:</strong> Products ready in <strong>Merchello &rarr; Catalog &amp; Marketing &rarr; Products</strong> with pricing, stock availability, and variant counts.</figcaption>
</figure>

---

## Path A: Drop-In Widgets (5 Minutes — Recommended)

Drop Merchello's self-hosted widgets directly into your existing Umbraco layout and templates—no JavaScript plumbing, no CDN dependencies, automatic Multi-Store/Market/Gross-VAT/28-language support, and full `.cshtml` override control whenever you want custom styling.

### 1. Register TagHelpers & Head Bootstrap

In `Views/_ViewImports.cshtml`:

```razor
@using Merchello.Widgets.Models
@addTagHelper *, Merchello
```

In your master layout's `<head>` (e.g. `Views/Layout.cshtml`):

```razor
<merchello-storefront-head />
```

`<merchello-storefront-head />` emits `<meta name="merchello-store">`, `window.merchelloStore`, `window.merchelloCurrency`, `/App_Plugins/Merchello/css/widgets.css`, and `/App_Plugins/Merchello/js/storefront/widgets.js` automatically.

### 2. Add Search, Country Switcher & Slide-Over Mini-Cart to Your Header

```razor
<header class="site-header">
    @await Component.InvokeAsync("MerchelloProductSearch", new { placeholder = "Search store..." })
    @await Component.InvokeAsync("MerchelloCountrySwitcher", new { reloadOnChange = true })
    @await Component.InvokeAsync("MerchelloMiniCart", new { triggerLabel = "Basket" })
</header>
```

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">https://your-store.com/</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Drop-In Live Search Autocomplete](../assets/screenshots/storefront-product-search.png){ loading=lazy }

<figcaption><strong><code>MerchelloProductSearch</code>:</strong> Debounced live autocomplete with thumbnails, prices, and stock badges.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">https://your-store.com/</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Drop-In Mini-Cart Drawer](../assets/screenshots/storefront-mini-cart-drawer.png){ loading=lazy }

<figcaption><strong><code>MerchelloMiniCart</code>:</strong> Slide-over cart drawer with quantity steppers, discount codes, and direct handoff to <code>/checkout</code>.</figcaption>
</figure>
</div>

### 3. Render a Product Shelf Anywhere

Drop `<merchello-products />` onto any Umbraco page (or wire a Category document type with a `collection` picker):

```razor
<merchello-products collection-slug="clothing" take="8" columns="4" show-add-to-cart="true" />
```

Need bespoke Tailwind or Bootstrap HTML for product cards? Copy one template to `~/Views/Shared/Merchello/Widgets/ProductCard.cshtml` and customize freely ([Customizable Razor Widgets](../widgets/razor-widgets.md)).

### 4. Add a Product Detail View (`~/Views/Products/Default.cshtml`)

`ProductContentFinder` routes `/{root-url}` (and `/{root-url}/{variant-url}`) to a virtual `MerchelloPublishedProduct` with zero Umbraco content nodes needed:

```razor
@model Merchello.Models.MerchelloProductViewModel
@inherits Umbraco.Cms.Web.Common.Views.UmbracoViewPage<Merchello.Models.MerchelloProductViewModel>
@{
    Layout = "~/Views/Layout.cshtml";
}

<h1>@Model.ProductRoot.RootName</h1>

<!-- Tax-inclusive, Market/Price-List, and FX-aware SSR price -->
<merchello-price product="Model.SelectedVariant" show-compare-at="true" show-tax-note="true" />

<!-- Live regional stock & shipping availability badge -->
@await Component.InvokeAsync("MerchelloProductAvailability", new { productId = Model.SelectedVariant.Id })

@if (Model.AllVariants.Count > 1)
{
    <select aria-label="Variant" onchange="window.location.href = this.value">
        @foreach (var v in Model.AllVariants)
        {
            <option value="@Model.GetVariantUrl(v)" selected="@Model.IsVariantSelected(v)">@v.Name (@v.Sku)</option>
        }
    </select>
}

<!-- One-click Add to Cart wired to the slide-over Mini-Cart drawer -->
@await Component.InvokeAsync("MerchelloAddToCart", new
{
    productId = Model.SelectedVariant.Id,
    showQuantity = true,
    openCart = true
})

<!-- Optional: Back-in-Stock Waitlist form (renders when out of stock) & Product Reviews -->
@await Component.InvokeAsync("MerchelloBackInStock", new { productId = Model.SelectedVariant.Id })
@await Component.InvokeAsync("MerchelloProductReviews", new
{
    productRootId = Model.ProductRoot.Id,
    productId = Model.SelectedVariant.Id
})
```

!!! tip "Add star ratings & rich-snippet JSON-LD on product pages"
    Pair `MerchelloProductReviews` with `@await Component.InvokeAsync("MerchelloStarRating", new { productRootId = Model.ProductRoot.Id, hideIfEmpty = true })` near the product title and `@await Component.InvokeAsync("MerchelloReviewSchema", new { productRootId = Model.ProductRoot.Id })` in `<head>` (see [Product Reviews](../products/product-reviews.md)).

### 5. Optional: Drop In Customer Account Portal & Gift Card Balance

Create an Umbraco `/account` page and add one line:

```razor
@await Component.InvokeAsync("MerchelloAccountPortal", new { loginUrl = "/login" })
```

Shoppers can now browse, search, add to cart, open the slide-over mini-cart, and click **Proceed to checkout** (`/checkout`)! See [Storefront Widgets Overview](../widgets/index.md) and [Styling & Copy-Paste Recipes](../widgets/recipes-and-styling.md) for theming with CSS variables and `::part()`.

---

## Path B: Full Custom Razor Views and REST APIs

Want 100% custom HTML, custom faceted filtering, or your own JavaScript framework? Use Merchello's Core services directly alongside `<merchello-storefront-head />` (so multi-store headers and widget events stay synchronized).

### Custom Category Listing (`Category.cshtml`)

Create a **Category** document type with a `collection` property using Merchello's **Collection Picker**, then query products with `IProductService`:

```razor
@inherits Umbraco.Cms.Web.Common.Views.UmbracoViewPage
@using Merchello.Core.Products.Extensions
@using Merchello.Core.Products.Models
@using Merchello.Core.Products.Services.Parameters
@inject Merchello.Core.Products.Services.Interfaces.IProductService ProductService
@inject Merchello.Core.Storefront.Services.Interfaces.IStorefrontContextService StorefrontContext
@inject Merchello.Core.Accounting.Services.Interfaces.ITaxService TaxService
@inject Merchello.Core.Shared.Services.Interfaces.ICurrencyService CurrencyService
@{
    Layout = "Layout.cshtml";
    var collection = Model.Value<IEnumerable<ProductCollection>>("collection")?.FirstOrDefault();
    var displayContext = await StorefrontContext.GetDisplayContextAsync();
    var page = collection == null ? null : await ProductService.QueryProducts(new ProductQueryParameters
    {
        CollectionIds = [collection.Id],
        OrderBy = ProductOrderBy.PriceAsc,
        CurrentPage = 1,
        AmountPerPage = 12,
        NoTracking = true,
        AvailabilityFilter = ProductAvailabilityFilter.Available
    });
}
<h1>@(collection?.Name ?? Model.Name)</h1>
@if (page is { Items.Count: > 0 })
{
    <div class="product-grid">
        @foreach (var product in page.Items)
        {
            var dp = await product.GetDisplayPriceAsync(displayContext, TaxService, CurrencyService);
            var url = product.ProductRoot?.RootUrl is { Length: > 0 } slug ? $"/{slug}" : "#";
            <article>
                <h2><a href="@url">@(product.ProductRoot?.RootName ?? product.Name)</a></h2>
                <p>@CurrencyService.FormatAmount(dp.Amount, dp.CurrencyCode)</p>
            </article>
        }
    </div>
}
```

For facet filtering, price range sliders, and bookmarkable pagination, move queries into a `RenderController` (see [`CategoryController`](./starter-site-walkthrough.md#categorycontroller)).

### Custom "Add to Basket" JavaScript (Multi-Store & Widget-Sync Safe)

!!! warning "Pass `SelectedVariant.Id`, never `ProductRoot.Id`"
    `POST /api/merchello/storefront/basket/add` requires the purchasable **variant** GUID (`Model.SelectedVariant.Id`). Even single-option products have a default `Product` variant underneath `ProductRoot`; sending `ProductRoot.Id` returns `400 Bad Request`.

Always send `X-Requested-With: XMLHttpRequest` (required by `StorefrontCsrfValidator` on storefront mutations), forward the active store key (`X-Merchello-Store`) from `<meta name="merchello-store">`, and dispatch `merchello:cart-updated` so any `<merchello-mini-cart>` or custom badge stays synchronized:

```javascript
async function addToBasket(variantId, quantity = 1) {
    const storeKey = document.querySelector('meta[name="merchello-store"]')?.content;
    const headers = {
        "Content-Type": "application/json",
        "X-Requested-With": "XMLHttpRequest"
    };
    if (storeKey) headers["X-Merchello-Store"] = storeKey;

    const res = await fetch("/api/merchello/storefront/basket/add", {
        method: "POST",
        headers,
        body: JSON.stringify({ productId: variantId, quantity })
    });
    const data = await res.json();
    if (res.ok && data.success) {
        window.dispatchEvent(new CustomEvent("merchello:cart-updated", { detail: data }));
        window.dispatchEvent(new CustomEvent("merchello:open-cart"));
    }
    return data;
}
```

### Dedicated Basket Page (`/basket`)

If you want a full-page basket in addition to the slide-over mini-cart drawer, create a `/basket` page calling `GET /api/merchello/storefront/basket?includeAvailability=true`, updating quantities via `POST /api/merchello/storefront/basket/update`, and linking to `/checkout`. See [`BasketController`](./starter-site-walkthrough.md#basketcontroller) for an SSR-hydrated implementation.

---

## Place Your First Test Order

Add an item to your basket, open `/checkout`, enter contact and shipping details, select **Purchase Order** (e.g. `PO-2026-0042`) or a configured sandbox gateway, and verify both the signed confirmation receipt and the new order under **Merchello → Sales → Orders**.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/checkout/confirmation/inv-0115</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Order Confirmation Receipt](../assets/screenshots/checkout-confirmation.png){ loading=lazy }

<figcaption><strong>Customer Receipt:</strong> Signed confirmation page with address details, shipping method, studio thumbnails, and savings breakdown.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/orders</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Orders Workspace in Backoffice](../assets/screenshots/backoffice-orders-list.png){ loading=lazy }

<figcaption><strong>Backoffice Ledger:</strong> Every checkout appears immediately in <strong>Merchello &rarr; Sales &rarr; Orders</strong> ready for payment capture and fulfilment.</figcaption>
</figure>
</div>

## Next Steps

- [Storefront Widgets Overview](../widgets/index.md) · [Customizable Razor Widgets](../widgets/razor-widgets.md) · [Price Display](../storefront/price-display.md)
- [Building Product Views](../products/product-views.md) · [Customizing Checkout Views](../checkout/checkout-razor.md) · [Multi-Store Guide](../global-commerce/multi-store.md) · [Go-Live Checklist](./go-live-checklist.md)
