---
description: Learn how Merchello routes virtual product URLs to Razor views without Umbraco content nodes, how to customize controllers or URL prefixes, and how to troubleshoot 404 errors.
---

# Product Page Routing

Merchello renders product pages directly at root-level URLs, such as `/classic-cotton-tee` or `/classic-cotton-tee/navy-large`, without requiring you to create Umbraco content nodes for every product. It does this by inserting a virtual `IPublishedContent` into Umbraco's routing pipeline whenever no real content node claims the URL.

## How a Product Request Is Routed

Three components work together to turn a URL into a rendered Razor view:

1. **[ProductContentFinder](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Routing/ProductContentFinder.cs):** registered right after Umbraco's built-in URL finder (`InsertAfter<ContentFinderByUrlNew, ProductContentFinder>()` on Umbraco 17; `InsertAfter<ContentFinderByUrl, ProductContentFinder>()` on Umbraco 18 & 19) and before `CheckoutContentFinder`.
2. **[MerchelloPublishedProduct](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Models/MerchelloPublishedProduct.cs):** virtual `IPublishedContent` wrapping the `ProductRoot`, `MerchelloProductViewModel`, and any optional Umbraco `IPublishedElement`.
3. **[MerchelloProductController](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/MerchelloProductController.cs):** Umbraco `RenderController` invoked automatically via route hijacking (`ContentType.Alias = "MerchelloProduct"`).

```text
Request: /uk/products/classic-cotton-tee/navy-large   (or /classic-cotton-tee/navy-large)
  ↓
Umbraco ContentFinderByUrl (ContentFinderByUrlNew on v17) → no content node found
  ↓
ProductContentFinder:
  1. Resolve active store via StoreRoutingHelper and strip any store path prefix (e.g. "/uk")
  2. Match full path first (IProductService.GetByRootUrlAsync(path)) — supports both single-segment
     ("classic-cotton-tee") and multi-segment ("products/classic-cotton-tee") RootUrls
  3. If no match and path contains "/", split on the LAST slash into "{rootUrl}/{variantUrl}"
     and look up IProductService.GetByRootUrlAsync(rootCandidate)
  4. If still no match, fall back to ICatalogLocalizationService.ResolveProductRootIdByLocalizedUrlAsync():
     optionally strips a leading configured language segment (e.g. "da/produkter/blaa-jakke"), then checks
     full localized path followed by last-slash "{localizedRootUrl}/{variantUrl}"
  5. Verify productRoot.IsCurrentlyPublished() (Draft / Archived / unscheduled products return false → 404)
     and enforce multi-store catalog restriction (GetAllowedProductRootIdsAsync)
  6. Resolve variant: if a variantUrl segment was matched, match Product.Url (case-insensitive) or return 404;
     otherwise pick Product.Default == true or first variant
  7. Build optional IPublishedElement, load culture translation + AlternateUrls, wrap in MerchelloPublishedProduct,
     and call request.SetPublishedContent(...)
  ↓
MerchelloProductController.Index() → resolves ~/Views/Products/{ViewAlias}.cshtml (or 404 if view missing)
```

If `ProductContentFinder` returns `false` (and neither `CheckoutContentFinder` nor Umbraco URL aliases match), Merchello's separate fallback **[`UrlRedirectContentFinder`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Routing/UrlRedirectContentFinder.cs)** checks merchant-activated or manual `301`/`302` redirects for the active store (preserving store path prefixes and query strings); if no redirect matches, Umbraco falls through to normal 404 handling. See [Product SEO, Redirects & Sitemap](product-seo.md) for URL change history flags, explicit redirect management, and `/sitemap-products.xml`.

## Root-Level URLs, Multi-Segment Slugs & Custom Prefixes

Because `ProductContentFinder` runs **after** Umbraco's URL content finder, **real Umbraco content nodes always win**:

- Creating an Umbraco page at `/classic-cotton-tee` intentionally overrides the virtual product route (useful for custom campaign or editorial landing pages).
- `ProductRoot.RootUrl` supports both root-level slugs (`classic-cotton-tee`) and multi-segment paths (`shop/classic-cotton-tee` or `products/clothing/classic-cotton-tee`) out of the box, with variant URLs resolved by splitting on the final `/` (`/{RootUrl}/{VariantUrl}`).

### How a Product URL Is Stored

Merchello stores the URL of a product the way it looks it up: in lower case and without spaces or slashes at its ends. `/My-Shirt/` becomes `my-shirt`.

- **You leave the URL blank:** it is made from the product name. When another product has that URL, it gets a number: `classic-tee`, `classic-tee-2`. A name without Latin letters or digits becomes `product`, `product-2` and so on, so type a better one.
- **You type a URL that another product has:** it is refused with an error, and nothing is saved. The same goes for a full web address, or a URL with `?`, `#`, `:` or `..`.
- **An import gives a URL that another product has:** the product keeps its own URL, everything else in the row is saved, and the import report has a warning.

Earlier versions did not check this. Two products that already have the same URL keep it until you change one of them.

Need a global prefix automatically injected without storing it in each product's `RootUrl` (or want completely custom routing)? You have three options:

1. **Multi-segment `RootUrl` or Store path prefix:** Set `RootUrl` directly (e.g. `shop/classic-cotton-tee`), or bind a store path prefix under **Merchello → Stores → Domains & Routing**.
2. **Custom `IContentFinder`:** Disable built-in routing (`"EnableProductRendering": false`), register your own `IContentFinder` that strips your chosen prefix, and reuse `IProductService.GetByRootUrlAsync()` + `MerchelloPublishedProduct`.
3. **Headless / custom MVC routes:** Disable `"EnableProductRendering"` and expose your own ASP.NET Core controller or frontend framework route (Next.js, Nuxt, Astro, etc.) backed by `IProductService` or the Storefront Catalog API.

### Multi-Store Path Prefixes & Catalog Filtering

In multi-store setups, `ProductContentFinder` automatically resolves the active store via `StoreRoutingHelper`:

- **Store path prefixes work out of the box:** If a store is bound to `/uk` (via **Merchello → Stores → Domains & Routing** or an Umbraco site root domain), `/uk/{RootUrl}` and `/uk/{RootUrl}/{VariantUrl}` automatically strip `/uk` and route to the product in the `uk` store context—with zero custom `IContentFinder` code.
- **Restricted store catalogs return `404`:** If a store enables **Restrict catalog to assigned products** and a product is not in that store's allow-list, `ProductContentFinder` returns `false` so the product returns `404 Not Found` on that storefront. See [Multi-Store Storefront, Routing & Checkout](../global-commerce/multi-store-storefront.md).

## View Resolution

`MerchelloProductController.ResolveViewPath()` maps `ProductRoot.ViewAlias` to a Razor view inside `~/Views/Products/`:

| `ProductRoot.ViewAlias` | Resolved View Path |
|-------------------------|--------------------|
| `null` or empty | `~/Views/Products/Default.cshtml` |
| `"Default"` | `~/Views/Products/Default.cshtml` |
| `"Gallery"` | `~/Views/Products/Gallery.cshtml` |
| `"Digital"` | `~/Views/Products/Digital.cshtml` |

!!! warning "A missing `Default.cshtml` returns 404"
    If `compositeViewEngine.GetView(null, viewPath, true)` cannot find the view file, `MerchelloProductController` safely returns **`404 Not Found`** instead of throwing an unhandled exception. Even if the product exists in the database, hitting `/{RootUrl}` will return 404 until `~/Views/Products/Default.cshtml` (or the assigned `ViewAlias` file) exists in your web project.

!!! note "Discovering views for the backoffice dropdown"
    `Merchello:ProductViewLocations` (default `["~/Views/Products/"]`) controls which folders `IProductService.GetAvailableViews()` scans for `.cshtml` files and precompiled Razor Class Library views shown in the backoffice View selector. If you move views to another folder at runtime, also override `ResolveViewPath()` in a custom controller (below).

## Troubleshooting 404s on Product Pages

If a product URL unexpectedly returns `404 Not Found`, check these five items in order:

1. **`EnableProductRendering` is enabled:** Confirm `Merchello:EnableProductRendering` is `true` (the default) in `appsettings.json`. If set to `false`, `ProductContentFinder` is not registered.
2. **The product is currently published (`IsCurrentlyPublished()`):** Products in **Draft** or **Archived** status—or **Scheduled** products whose `PublishStartUtc` / `PublishEndUtc` window is not currently active—return `404 Not Found` on the storefront.
3. **The Razor view file exists:** Verify `~/Views/Products/Default.cshtml` (or `~/Views/Products/{ViewAlias}.cshtml` if the product uses a custom `ViewAlias`) exists in your host project. Remember that a missing view returns `404`, not `500`.
4. **The `RootUrl` (and variant `Url`) slug matches:** Check the product's **URL** field (and any localized URL translation) in the backoffice. While multi-segment `RootUrl`s such as `shop/classic-cotton-tee` are supported directly, the request path (after stripping any store or culture prefix) must match either `/{RootUrl}` or `/{RootUrl}/{VariantUrl}`. A URL that was saved by a version before 2.17.0, 3.17.0 or 4.17.0 with a slash at the start or end, or with capitals, is not found: type it again and save. If the page shows a different product, both have the same URL: change one of them.
5. **No Umbraco content node is overriding the slug (or store catalog restriction):** Check the Umbraco **Content** tree for a node using the same slug, and in multi-store setups verify the product is assigned under **Merchello → Stores → Manage → Catalog & Warehouses** if catalog restriction is enabled.

## Disabling Virtual Product Routing

For headless storefronts or sites that manage their own product routes, disable integrated rendering in `appsettings.json`:

```json
{
  "Merchello": {
    "EnableProductRendering": false
  }
}
```

When `false`, `ProductContentFinder` is skipped while `CheckoutContentFinder` (if `EnableCheckout` is `true`) continues to work normally.

All five Merchello picker property editors (`ProductPicker`, `CollectionPicker`, `ProductTypePicker`, `FilterGroupPicker`, and `FilterValuePicker`) implement `IDeliveryApiPropertyValueConverter`, so Umbraco's Content Delivery API serializes picked products, collections, product types, and filters cleanly as public, cycle-free DTOs (`DeliveryApiProductDto`, etc.) without exposing internal fields like `CostOfGoods` or `SupplierSku`. See the [Headless & SPA Guide](../getting-started/headless-spa-guide.md) for full headless setup and a custom catalog API recipe.

## Customizing the Controller

Because Umbraco route hijacking matches the controller class name to `ContentType.Alias` (`"MerchelloProduct"`), create your own `MerchelloProductController` inheriting `Merchello.Controllers.MerchelloProductController`:

```csharp
namespace MySite.Controllers;

public class MerchelloProductController(
    ILogger<MerchelloProductController> logger,
    ICompositeViewEngine compositeViewEngine,
    IUmbracoContextAccessor umbracoContextAccessor)
    : Merchello.Controllers.MerchelloProductController(
        logger, compositeViewEngine, umbracoContextAccessor)
{
    protected override MerchelloProductViewModel CreateViewModel(MerchelloPublishedProduct product)
    {
        var model = base.CreateViewModel(product);
        // Enrich or wrap the view model
        return model;
    }

    protected override string ResolveViewPath(MerchelloPublishedProduct product)
    {
        var alias = string.IsNullOrWhiteSpace(product.ViewAlias) ? "Default" : product.ViewAlias;
        return $"~/Views/Products/{alias}.cshtml";
    }
}
```

## Reference: `MerchelloPublishedProduct`

| Property | Value |
|----------|-------|
| `ContentType.Alias` | `"MerchelloProduct"` (triggers route hijacking to `MerchelloProductController`) |
| `Name` / `Key` / `UrlSegment` | `ProductRoot.RootName`, `ProductRoot.Id`, `ProductRoot.RootUrl` |
| `ViewModel` | `MerchelloProductViewModel` for the matched root and variant |
| `ViewAlias` | `ProductRoot.ViewAlias` |
| `Properties` / `GetProperty(alias)` | Delegated to the product's `IPublishedElement` when `ElementTypeAlias` and `ElementPropertyData` are configured (see [Element Type Properties](./element-type-properties.md)) |

## Next Steps

- [Building Product Views](./product-views.md): build `Default.cshtml` with pricing, stock, variants, and add-to-basket
- [Element Type Properties](./element-type-properties.md): attach Umbraco Element Type properties to products
- [Products Overview](./products-overview.md): `ProductRoot` and `Product` data model
