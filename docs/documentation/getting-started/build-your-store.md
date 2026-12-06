---
description: Step-by-step developer guide to adding category listings, virtual product pages, Add to Basket, a mini-cart badge, and a basket page to an existing Umbraco site with Merchello.
---

# Build Your Store

Once you have [installed `Umbraco.Community.Merchello`](./installation.md) and called `.AddMerchello()` in `Program.cs`, Merchello already provides the **backoffice**, **REST APIs**, **virtual product routing**, and the **built-in `/checkout/*` flow**.

To turn an existing Umbraco site into a working shop, build four storefront pieces: a **Category listing**, a **Product view**, **Add to Basket + Mini-Cart**, and a **Basket page**.

## Step 1: Set Up Catalog Essentials

Open the **Merchello** section in Umbraco and either:

- **Fastest for local dev:** Set `"InstallSeedData": true` in `appsettings.json`, click the **Merchello** root node, and click **Install Sample Data** ([Seed Data](./seed-data.md)).
- **Start clean:** Complete the **Setup Wizard** (configures store currency, default country, tax group, and a flat-rate shipping option in Simple Mode), then create a **Collection** under **Merchello > Collections** and your first **Product** under **Merchello > Products** (name, URL slug like `classic-tee`, SKU, price, stock, tax group, and collection).

## Step 2: Build a Category Listing Page

Create a **Category** document type in Umbraco with a `collection` property using Merchello's **Collection Picker** property editor. Create a content node (e.g. `/shop`) and pick your collection.

```razor
@inherits Umbraco.Cms.Web.Common.Views.UmbracoViewPage
@using Merchello.Core.Products.Models
@using Merchello.Core.Products.Services.Parameters
@using Merchello.Core.Storefront.Services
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
                <p>@dp.CurrencySymbol@dp.Amount.ToString($"N{dp.DecimalPlaces}")</p>
            </article>
        }
    </div>
}
```

!!! tip "Move queries into a `RenderController` for filtering & pagination"
    See `CategoryController` in the [Starter Site Walkthrough](./starter-site-walkthrough.md#categorycontroller) when you add filter sidebars, sorting, and paging.

## Step 3: Create `~/Views/Products/Default.cshtml`

Product pages need **no Umbraco content nodes**. `ProductContentFinder` intercepts `/{root-url}` (and `/{root-url}/{variant-url}`) into a virtual `MerchelloPublishedProduct`, and `MerchelloProductController` renders `~/Views/Products/Default.cshtml` with a `MerchelloProductViewModel`.

```razor
@model Merchello.Models.MerchelloProductViewModel
@inherits Umbraco.Cms.Web.Common.Views.UmbracoViewPage<Merchello.Models.MerchelloProductViewModel>
@using Merchello.Core.Storefront.Services
@inject Merchello.Core.Storefront.Services.Interfaces.IStorefrontContextService StorefrontContext
@inject Merchello.Core.Accounting.Services.Interfaces.ITaxService TaxService
@inject Merchello.Core.Shared.Services.Interfaces.ICurrencyService CurrencyService
@{
    Layout = "~/Views/Layout.cshtml";
    var ctx = await StorefrontContext.GetDisplayContextAsync();
    var price = await Model.SelectedVariant.GetDisplayPriceAsync(ctx, TaxService, CurrencyService);
    var avail = await StorefrontContext.GetProductAvailabilityAsync(Model.SelectedVariant, quantity: 1);
    var canBuy = avail.CanShipToLocation && avail.HasStock && Model.AvailableForPurchase;
}

<h1>@Model.ProductRoot.RootName</h1>
<p>@ctx.CurrencySymbol@price.Amount.ToString($"N{price.DecimalPlaces}") @(price.IncludesTax ? "(inc. tax)" : "")</p>

@if (Model.AllVariants.Count > 1)
{
    <select aria-label="Variant" onchange="window.location.href = this.value">
        @foreach (var v in Model.AllVariants)
        {
            <option value="@Model.GetVariantUrl(v)" selected="@Model.IsVariantSelected(v)">@v.Name (@v.Sku)</option>
        }
    </select>
}

<button type="button" id="add-to-basket" data-variant-id="@Model.SelectedVariant.Id" disabled="@(!canBuy)">
    @(canBuy ? "Add to Basket" : avail.Message)
</button>
<p id="basket-status" role="status"></p>
```

## Step 4: Wire "Add to Basket" & Mini-Cart Badge

Merchello's cookie-backed storefront API works with plain `fetch()` — no frontend framework required.

!!! warning "Pass `SelectedVariant.Id`, never `ProductRoot.Id`"
    `POST /api/merchello/storefront/basket/add` requires the purchasable **variant** GUID (`Model.SelectedVariant.Id`). Even single-option products have a default `Product` variant underneath `ProductRoot`. Sending `ProductRoot.Id` returns `400 Bad Request`.

Add a mini-cart link to your shared layout (`<a href="/basket">Basket (<span id="mini-cart-count">0</span>)</a>`) and load `wwwroot/js/storefront.js`:

```javascript
async function refreshMiniCart() {
    const badge = document.getElementById("mini-cart-count");
    if (!badge) return;
    const res = await fetch("/api/merchello/storefront/basket/count");
    if (res.ok) badge.textContent = (await res.json()).itemCount ?? 0;
}

document.addEventListener("DOMContentLoaded", () => {
    refreshMiniCart();
    const btn = document.getElementById("add-to-basket");
    if (!btn) return;

    btn.addEventListener("click", async () => {
        btn.disabled = true;
        try {
            const res = await fetch("/api/merchello/storefront/basket/add", {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({ productId: btn.dataset.variantId, quantity: 1 })
            });
            const data = await res.json();
            document.getElementById("basket-status").textContent = data.message || "Updated basket";
            if (data.success) {
                const badge = document.getElementById("mini-cart-count");
                if (badge) badge.textContent = data.itemCount;
            }
        } finally { btn.disabled = false; }
    });
});
```

## Step 5: Build a Basket Page

Create an Umbraco page at `/basket` that reads `GET /api/merchello/storefront/basket?includeAvailability=true`, updates quantities via `POST /api/merchello/storefront/basket/update`, and links to `/checkout`:

```html
<div id="basket-root">Loading...</div>
<script>
async function renderBasket() {
    const root = document.getElementById("basket-root");
    const basket = await fetch("/api/merchello/storefront/basket?includeAvailability=true").then(r => r.json());
    if (basket.isEmpty) { root.textContent = "Your basket is empty."; return; }

    const list = document.createElement("ul");
    for (const item of basket.items.filter(i => i.lineItemType === "Product")) {
        const li = document.createElement("li");
        const minus = Object.assign(document.createElement("button"), { textContent: "−", onclick: () => setQty(item.id, item.quantity - 1) });
        const plus = Object.assign(document.createElement("button"), { textContent: "+", onclick: () => setQty(item.id, item.quantity + 1) });
        const total = item.formattedDisplayLineTotalWithAddons || item.formattedDisplayLineTotal;
        li.append(`${item.productRootName || item.name} (${total}) `, minus, ` ${item.quantity} `, plus);
        list.append(li);
    }

    const subtotal = document.createElement("p");
    subtotal.textContent = `Subtotal: ${basket.displayPricesIncTax ? basket.formattedTaxInclusiveDisplaySubTotal : basket.formattedDisplaySubTotal}`;
    const checkout = Object.assign(document.createElement("a"), { href: "/checkout", textContent: "Proceed to Checkout" });
    root.replaceChildren(list, subtotal, checkout);
}

async function setQty(lineItemId, quantity) {
    await fetch("/api/merchello/storefront/basket/update", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ lineItemId, quantity }) // quantity <= 0 removes item
    });
    await renderBasket();
    if (typeof refreshMiniCart === "function") await refreshMiniCart();
}
document.addEventListener("DOMContentLoaded", renderBasket);
</script>
```

## Step 6: Place a Test Order

1. Visit your category page, open a product, and click **Add to Basket**.
2. Open `/basket`, test the `+`/`-` buttons, and click **Proceed to Checkout** (`/checkout`).
3. Enter contact and shipping details and pick a shipping method.
4. Choose **Purchase Order** (enabled by default by the built-in Manual Payment provider) and enter a test reference such as `TEST-001` — or configure a sandbox gateway under **Merchello > Providers > Payments**.
5. Submit the order, confirm the confirmation page loads, and review the resulting invoice and order in **Merchello > Orders**.

## Next Steps

- [Building Product Views](../products/product-views.md) — galleries, rich text descriptions, SEO metadata, and add-ons
- [Price Display](../storefront/price-display.md) — tax-inclusive pricing, multi-currency conversion, and rounding rules
- [Customizing Checkout Views](../checkout/checkout-razor.md) — checkout branding, `data-checkout-slot` injection, and view overrides
- [Go-Live Checklist](./go-live-checklist.md) — production security, live payments, shipping, tax, and health checks
