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
Request: /classic-cotton-tee/navy-large
  ↓
Umbraco ContentFinderByUrl (ContentFinderByUrlNew on v17) → no content node found
  ↓
ProductContentFinder:
  1. Split path into at most 2 segments: ["classic-cotton-tee", "navy-large"]
  2. Look up ProductRoot by RootUrl (IProductService.GetByRootUrlAsync)
  3. 2 segments → match variant by Product.Url (case-insensitive); if missing, return false (404)
     1 segment  → pick Product.Default == true, or first variant
  4. Build optional IPublishedElement when ElementTypeAlias and stored properties exist
  5. Wrap in MerchelloPublishedProduct and call request.SetPublishedContent(...)
  ↓
MerchelloProductController.Index() → resolves ~/Views/Products/{ViewAlias}.cshtml (or 404 if view missing)
```

If no `ProductRoot` matches the first segment, or if a second segment does not match any variant, `ProductContentFinder` checks any merchant-activated or manual `301`/`302` redirects for the active store (preserving store path prefixes and query strings); if no redirect matches, it returns `false` and Umbraco falls through to normal 404 handling. See [Product SEO, Redirects & Sitemap](product-seo.md) for URL change history flags, explicit redirect management, and `/sitemap-products.xml`.

## Root-Level URLs vs. Custom Prefixes

Because `ProductContentFinder` runs **after** Umbraco's URL content finder, **real Umbraco content nodes always win**:

- Creating an Umbraco page at `/classic-cotton-tee` intentionally overrides the virtual product route (useful for custom campaign or editorial landing pages).
- Out of the box, virtual product URLs live at the site root (`/{RootUrl}` and `/{RootUrl}/{VariantUrl}`).

Need a URL prefix such as `/shop/{slug}` or `/products/{slug}`? You have two options:

1. **Custom `IContentFinder`:** Disable built-in routing (`"EnableProductRendering": false`), register your own `IContentFinder` that matches paths starting with `/shop/`, and reuse `IProductService.GetByRootUrlAsync()` + `MerchelloPublishedProduct`.
2. **Headless / custom MVC routes:** Disable `"EnableProductRendering"` and expose your own ASP.NET Core controller or frontend framework route (Next.js, Nuxt, Astro, etc.) backed by `IProductService` or your own API endpoints.

### Multi-Store Path Prefixes & Catalog Filtering

In multi-store setups, `ProductContentFinder` automatically resolves the active store via `StoreRoutingHelper`:

- **Store path prefixes work out of the box:** If a store is bound to `/uk` (via **Merchello > Stores > Domains & Routing** or an Umbraco site root domain), `/uk/{RootUrl}` and `/uk/{RootUrl}/{VariantUrl}` automatically strip `/uk` and route to the product in the `uk` store context—with zero custom `IContentFinder` code.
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

If a product URL unexpectedly returns `404 Not Found`, check these four items in order:

1. **`EnableProductRendering` is enabled:** Confirm `Merchello:EnableProductRendering` is `true` (the default) in `appsettings.json`. If set to `false`, `ProductContentFinder` is not registered.
2. **The Razor view file exists:** Verify `~/Views/Products/Default.cshtml` (or `~/Views/Products/{ViewAlias}.cshtml` if the product uses a custom `ViewAlias`) exists in your host project. Remember that a missing view returns `404`, not `500`.
3. **The `RootUrl` (and variant `Url`) slug matches:** Check the product's **URL** field in the backoffice. Product URLs have at most two segments (`/{RootUrl}` or `/{RootUrl}/{VariantUrl}`); extra path prefixes like `/shop/classic-cotton-tee` will 404 unless you added a custom `IContentFinder`.
4. **No Umbraco content node is overriding the slug (or store catalog restriction):** Check the Umbraco **Content** tree for a node using the same slug, and in multi-store setups verify the product is assigned under **Merchello > Stores > Manage > Catalog & Warehouses** if catalog restriction is enabled.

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
