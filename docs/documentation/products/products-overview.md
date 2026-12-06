# Products Overview

Merchello models products in a two-level hierarchy: **`ProductRoot`** (shared parent configuration) and **`Product`** (purchasable variant/SKU).

> **Invariant:** `ProductRoot` owns parent-level config (`TaxGroupId`, `ProductTypeId`, option definitions, default packages, SEO, collections, `AllowExternalCarrierShipping`). `Product` owns SKU, price, per-warehouse stock, and per-variant shipping/package overrides. Tax groups live only on the root and flow through to every variant and line item.

## ProductRoot vs Product

| Concern | `ProductRoot` ([source](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Models/ProductRoot.cs)) | `Product` ([source](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Models/Product.cs)) |
|---------|-------------|-----------|
| Identity | `Id`, `RootName`, `RootUrl` | `Id`, `ProductRootId`, `Default`, `Name`, `Url`, `Sku`, `Gtin`, `SupplierSku` |
| Pricing | — | `Price` (net), `CostOfGoods`, `PreviousPrice`, `OnSale` |
| Availability & Stock | `ProductRootWarehouses` (priority) | `AvailableForPurchase`, `CanPurchase`, `ProductWarehouses` (stock), `TotalStock` |
| Tax & Classification | `TaxGroupId`, `ProductTypeId`, `Collections` | Inherited from root; `Filters` assigned per variant |
| Options | `ProductOptions` (variant + add-on) | `VariantOptionsKey` (comma-separated option value IDs) |
| Media & Content | `RootImages`, `Description`, `ViewAlias`, `ElementTypeAlias`, `ElementPropertyData` | `Images`, `ExcludeRootProductImages` |
| SEO & Feeds | `PageTitle`, `MetaDescription`, `CanonicalUrl`, `OpenGraphImage`, `NoIndex`, `GoogleShoppingFeedCategory`, `ShoppingFeedBrand`, `ShoppingFeedCondition` | `RemoveFromFeed`, variant feed overrides (`ShoppingFeed*`) |
| Shipping & Packages | `IsDigitalProduct`, `AllowExternalCarrierShipping` (default `true`), `DefaultPackageConfigurations` | `ShippingRestrictionMode`, `ShippingOptions`, `AllowedShippingOptions`, `ExcludedShippingOptions`, `PackageConfigurations`, `HsCode` |
| Extensibility | `ExtendedData` (`Dictionary<string, object>`) | — |

Every `ProductRoot` has at least one `Product` (its default variant, `Default = true`). When a product has variant options, each combination generates a separate `Product` (e.g., `Name = "Blue - Large"`, `Url = "blue-large"`).

## Product URLs

Products render at root-level URLs without Umbraco content nodes:

- **Default variant:** `/{RootUrl}` (e.g., `/mesh-office-chair`)
- **Specific variant:** `/{RootUrl}/{VariantUrl}` (e.g., `/mesh-office-chair/blue-large`)

`RootUrl` and `Product.Url` are auto-generated from `RootName` and `Name` via `SlugHelper`.

## Creating Products

Create products through [`IProductService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Services/Interfaces/IProductService.cs). Create the root with a default variant first, then add options via `SaveProductOptions()` to generate variants:

```csharp
var createResult = await productService.CreateProductRoot(new CreateProductRootDto
{
    RootName = "Classic T-Shirt",
    TaxGroupId = taxGroup.Id,
    ProductTypeId = productType.Id,
    CollectionIds = [collectionId],
    WarehouseIds = [warehouseId],
    DefaultVariant = new CreateVariantDto
    {
        Name = "Classic T-Shirt",
        Sku = "CLASSIC-TSHIRT",
        Price = 29.99m,
        CostOfGoods = 12.00m,
        AvailableForPurchase = true,
        CanPurchase = true
    }
}, cancellationToken);
```

> **Warning:** Never instantiate `ProductRoot` or `Product` directly with `new`. Always use `IProductService` (or internal factories), which handle slug generation, variant key calculation, notifications, and database consistency.

## Key Capabilities

- **Tax Groups:** Every `ProductRoot` requires a `TaxGroupId`. The ID flows through `LineItem` to orders and invoices, where tax providers resolve applicable rates.
- **Product Types:** Logical categories (e.g., `"Clothing"`, `"Electronics"`) managed via `IProductTypeService` and assigned on `ProductRoot.ProductTypeId`. See [Product Types](./product-types.md).
- **Digital Products:** Setting `IsDigitalProduct = true` removes warehouse/shipping requirements, enforces customer accounts (no guest checkout), disallows variant options (`IsVariant = true`), auto-completes digital-only invoices on payment, and stores download settings in `ProductRoot.ExtendedData`. See [Digital Products](./digital-products.md).
- **Images:** Stored as Umbraco media GUID strings and resolved with `MediaCache` (`ToMedia()`). Views combine `Product.Images` followed by `ProductRoot.RootImages`, unless `Product.ExcludeRootProductImages = true` (which hides root images for that variant).

## Shipping Restrictions

Control eligible shipping options per variant via `Product.ShippingRestrictionMode`:

| Mode | Behavior |
|------|----------|
| `None` | Use base shipping options from assigned warehouses (or `Product.ShippingOptions`) |
| `AllowList` | Restrict to `Product.AllowedShippingOptions` only |
| `ExcludeList` | Base options minus `Product.ExcludedShippingOptions` |

On the root, `AllowExternalCarrierShipping` (default `true`) controls whether dynamic carrier providers (UPS, FedEx, DHL Express, EasyPost, Shipmondo) can quote for the product; when `false`, only flat-rate options apply.

## Querying Products

Use `IProductService.QueryProducts()` with `ProductQueryParameters`:

```csharp
var results = await productService.QueryProducts(new ProductQueryParameters
{
    CollectionIds = [collectionId],
    FilterKeys = selectedFilters,
    MinPrice = 10m,
    MaxPrice = 100m,
    OrderBy = ProductOrderBy.PriceAsc,
    CurrentPage = 1,
    AmountPerPage = 12,
    AvailabilityFilter = ProductAvailabilityFilter.Available,
    NoTracking = true
});
```

By default, `QueryProducts()` returns only the default variant per root (`AllVariants = false`). When `FilterKeys` is provided, it collapses matching variants to one per `ProductRoot` (preferring the default variant). Use `QueryProductsSummary()` for lightweight projected list DTOs.

## Next Steps

- [Variants, Options, and Add-ons](./variants-and-options.md) -- variant generation and add-on modifiers
- [Product Page Routing](./product-routing.md) -- virtual root-level URL routing
- [Building Product Views](./product-views.md) -- Razor views, pricing, and availability
- [Product Collections](./collections-and-categories.md) -- categories and catalog queries
- [Inventory and Stock](./inventory-and-stock.md) -- per-warehouse stock lifecycle
