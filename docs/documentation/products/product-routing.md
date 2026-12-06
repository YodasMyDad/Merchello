# Product Page Routing

Merchello renders products at root-level URLs (such as `/mesh-office-chair` or `/mesh-office-chair/blue-large`) without Umbraco content nodes by inserting a virtual `IPublishedContent` into Umbraco's routing pipeline.

## Routing Pipeline

Three components handle product requests:

1. **[ProductContentFinder](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Routing/ProductContentFinder.cs)** — registered via `InsertAfter<ContentFinderByUrlNew, ProductContentFinder>()` on Umbraco 17 (`InsertAfter<ContentFinderByUrl, ProductContentFinder>()` on Umbraco 18), before `CheckoutContentFinder`, so real Umbraco content nodes always take priority.
2. **[MerchelloPublishedProduct](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Models/MerchelloPublishedProduct.cs)** — virtual `IPublishedContent` wrapping `ProductRoot`, `MerchelloProductViewModel`, and any optional `IPublishedElement`.
3. **[MerchelloProductController](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/MerchelloProductController.cs)** — Umbraco `RenderController` invoked via route hijacking (`ContentType.Alias = "MerchelloProduct"`).

```text
Request: /mesh-office-chair/blue-large
  ↓
Umbraco ContentFinderByUrl (ContentFinderByUrlNew on v17) → no content node found
  ↓
ProductContentFinder:
  1. Split path into at most 2 segments: ["mesh-office-chair", "blue-large"]
  2. Look up ProductRoot by RootUrl (IProductService.GetByRootUrlAsync)
  3. 2 segments → match variant by Product.Url (case-insensitive); if missing, return false (404)
     1 segment  → pick Product.Default == true, or first variant
  4. Build optional IPublishedElement when ElementTypeAlias and stored properties exist
  5. Wrap in MerchelloPublishedProduct and call request.SetPublishedContent(...)
  ↓
MerchelloProductController.Index() → renders resolved Razor view (or 404 if view missing)
```

If no `ProductRoot` matches the first segment — or a second segment does not match any variant — `ProductContentFinder` returns `false` and Umbraco falls through to normal 404 handling.

### Key `MerchelloPublishedProduct` Properties

| Property | Value |
|----------|-------|
| `ContentType.Alias` | `"MerchelloProduct"` (triggers route hijacking to `MerchelloProductController`) |
| `Name` / `Key` / `UrlSegment` | `ProductRoot.RootName`, `ProductRoot.Id`, `ProductRoot.RootUrl` |
| `ViewModel` | `MerchelloProductViewModel` for the matched root and variant |
| `ViewAlias` | `ProductRoot.ViewAlias` |
| `Properties` / `GetProperty(alias)` | Delegated to the product's `IPublishedElement` (if configured) |

## View Resolution

`MerchelloProductController.ResolveViewPath()` maps `ProductRoot.ViewAlias` to a Razor view:

| `ViewAlias` | Resolved Path |
|-------------|---------------|
| `null` | `~/Views/Products/Default.cshtml` |
| `"Default"` | `~/Views/Products/Default.cshtml` |
| `"Gallery"` | `~/Views/Products/Gallery.cshtml` |
| `"Digital"` | `~/Views/Products/Digital.cshtml` |

If `compositeViewEngine.GetView(null, viewPath, true)` fails, the controller returns `NotFound()` (404) instead of throwing.

> **Note:** `Merchello:ProductViewLocations` (default `["~/Views/Products/"]`) controls where `IProductService.GetAvailableViews()` discovers physical `.cshtml` files and precompiled Razor Class Library views for the backoffice dropdown. To render views from a custom location at runtime, also override `ResolveViewPath()` in a custom controller.

## Enabling and Disabling

For headless storefronts that provide their own product routing, disable integrated rendering in `appsettings.json`:

```json
{
  "Merchello": {
    "EnableProductRendering": false
  }
}
```

When `false`, `ProductContentFinder` is not registered (while `CheckoutContentFinder`, if enabled, still registers after Umbraco's URL content finder).

## Customizing the Controller

Because Umbraco route hijacking matches the controller name to `ContentType.Alias` (`"MerchelloProduct"`), define your own `MerchelloProductController` inheriting `Merchello.Controllers.MerchelloProductController`:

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

## Umbraco Content Precedence and Element Properties

- **Content wins:** Because `ProductContentFinder` runs after Umbraco's URL content finder (`ContentFinderByUrlNew` on v17 / `ContentFinderByUrl` on v18), creating an Umbraco content node at `/mesh-office-chair` overrides the virtual product route.
- **Element properties:** When `ProductRoot.ElementTypeAlias` is set and `ElementPropertyData` contains values, `ProductContentFinder` builds an `IPublishedElement` and attaches it to `MerchelloPublishedProduct` so views can call `Model.Content.Value<T>("alias")`. See [Element Type Properties](./element-type-properties.md).

## Next Steps

- [Building Product Views](./product-views.md) -- rendering product views with `MerchelloProductViewModel`
- [Element Type Properties](./element-type-properties.md) -- adding custom Umbraco properties to products
- [Products Overview](./products-overview.md) -- product root and variant model
