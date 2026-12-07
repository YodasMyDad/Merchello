---
description: Understand Merchello's two-level ProductRoot and Product data model, product URLs, storefront queries, shipping restrictions, and how to create simple, variant, add-on, and digital products.
---

# Products Overview

Merchello models every item in your catalogue with a two-level hierarchy: a **`ProductRoot`** for shared parent settings, and one or more **`Product`** rows for the actual purchasable SKUs.

## The Mental Model

Think of a **Classic Cotton Tee** sold in 3 colours (Black, White, Navy) and 4 sizes (S, M, L, XL):

- **1 `ProductRoot`** holds everything shared across the shirt: the product name, URL slug (`/classic-cotton-tee`), tax group, description, root gallery images, collections, SEO metadata, and option definitions.
- **12 `Product` variants** (3 × 4) hold what changes per SKU: SKU code (`TEE-BLK-M`), net price, sale price, per-warehouse stock, and variant-specific photos.

Even a single-SKU product follows this model: it has 1 `ProductRoot` and 1 default `Product` (`Default = true`).

```mermaid
flowchart LR
    Root["ProductRoot<br/>Classic Cotton Tee (/classic-cotton-tee)<br/>TaxGroupId · Description · RootImages · Options"]
    Root --> V1["Product (Default)<br/>TEE-BLK-S · $19.99 · Stock: 184"]
    Root --> V2["Product<br/>TEE-BLK-M · $19.99 · Stock: 235"]
    Root --> V3["Product<br/>TEE-NVY-L · $19.99 · Stock: 206"]
    Root --> V4["... (12 Variants total)"]
```

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/products</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Backoffice Products List](../assets/screenshots/backoffice-products-list.png){ loading=lazy }

<figcaption><strong>Catalogue List:</strong> Filter products by type, collection, availability, or stock state, with instant variant counts.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/products/classic-cotton-tee</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Product Root Detail Editor](../assets/screenshots/backoffice-product-detail.png){ loading=lazy }

<figcaption><strong>Product Root Editor:</strong> Shared name, tax group, view template, Element Type properties, digital toggle, media, SEO, and variants.</figcaption>
</figure>
</div>

!!! warning "Key invariant"
    `TaxGroupId`, `ProductTypeId`, option definitions, default packages, and `AllowExternalCarrierShipping` live on **`ProductRoot`** and flow down to every variant and order line item. SKU, net `Price`, stock (`ProductWarehouses`), and shipping restrictions live on **`Product`**.

### The Four Product Shapes

| Shape | How it is modeled | Typical example |
|-------|-------------------|-----------------|
| **Simple product** | 1 `ProductRoot` + 1 default `Product` (no variant options) | Ceramic mug, book, single-size accessory |
| **Variant product** | 1 `ProductRoot` + N `Product` variants generated from `IsVariant = true` options | Apparel (colour × size), furniture finishes |
| **Product with add-ons** | Simple or variant product + `IsVariant = false` options with `PriceAdjustment`, `CostAdjustment`, and `SkuSuffix` | Gift wrapping (+£4.99), monogram engraving (+£10) |
| **Digital product** | `IsDigitalProduct = true`, 1 default `Product`, no warehouses/shipping, add-on options only (no variant options), customer account required | Ebooks, software licenses, downloadable audio |

## Product URLs

Merchello serves product pages directly at root-level URLs. No Umbraco content nodes are required:

- **Default variant:** `/{RootUrl}` (e.g., `/classic-cotton-tee`)
- **Specific variant:** `/{RootUrl}/{VariantUrl}` (e.g., `/classic-cotton-tee/navy-large`)

`RootUrl` and `Product.Url` are auto-generated from `RootName` and `Name` via `SlugHelper` when a product is created. See [Product Page Routing](./product-routing.md) to learn how requests map to Razor views and how Umbraco content nodes take precedence.

## Querying Products for the Storefront

For category pages, search results, and featured product grids, inject `IProductService` and call `QueryProducts()` with `ProductQueryParameters`:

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
}, cancellationToken);
```

- By default (`AllVariants = false`), `QueryProducts()` returns **one row per `ProductRoot`** (its default variant).
- Filter by product type alias via `ProductTypeAlias`, and filter stock via `StockStatusFilter` (`LowStock` automatically uses your Store `LowStockThreshold`, default `5`, when `LowStockThreshold` is not explicitly set on the query).
- When `FilterKeys` is supplied, matching variants still collapse to one result per `ProductRoot` (preferring the default variant).
- Need a fast listing grid without full navigation graphs? Call `QueryProductsSummary()` for lightweight projected DTOs.
- **Headless / Umbraco Content Delivery API:** All five Merchello catalog picker editors (`ProductPicker`, `CollectionPicker`, `ProductTypePicker`, `FilterGroupPicker`, `FilterValuePicker`) implement `IDeliveryApiPropertyValueConverter`, returning cycle-free, public-safe DTOs (`DeliveryApiProductDto`, etc.) without internal merchant fields like `CostOfGoods` or `SupplierSku` (see the [Headless & SPA Guide](../getting-started/headless-spa-guide.md)).

## Creating Products: Backoffice vs. Code

Most merchants create and maintain products in the **Merchello → Products** workspace in the Umbraco backoffice (or bulk-import via [CSV Import / Export](./product-import-export.md)).

When importing from an ERP, PIM, or custom seed script, always go through [`IProductService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Services/Interfaces/IProductService.cs). Create the `ProductRoot` with its default variant first, then call `SaveProductOptions()` if you need to generate a variant matrix or add-ons:

```csharp
var createResult = await productService.CreateProductRoot(new CreateProductRootDto
{
    RootName = "Classic Cotton Tee",
    TaxGroupId = taxGroup.Id,
    ProductTypeId = productType.Id,
    CollectionIds = [collectionId],
    WarehouseIds = [warehouseId],
    DefaultVariant = new CreateVariantDto
    {
        Name = "Classic Cotton Tee",
        Sku = "CLASSIC-TEE",
        Price = 29.99m,
        CostOfGoods = 12.00m,
        AvailableForPurchase = true,
        CanPurchase = true
    }
}, cancellationToken);
```

!!! warning "Never instantiate entities with `new`"
    Do not create `ProductRoot` or `Product` with `new ProductRoot { ... }`. Always use `IProductService` so slug generation, variant option keys, notifications, and database invariants stay consistent.

### Images, Tax Groups, and Product Types

- **Tax Groups:** Every `ProductRoot` requires a `TaxGroupId`. That ID flows onto every `LineItem`, `Order`, and `Invoice` so tax providers calculate accurate regional rates.
- **Product Types:** Logical groupings (e.g., `"Clothing"`, `"Electronics"`) managed through `IProductTypeService` and assigned on `ProductRoot.ProductTypeId`. See [Product Types](./product-types.md).
- **Images:** Stored as Umbraco media GUID strings and resolved in Razor with `MediaCache` via `.ToMedia(MediaCache)`. Product views merge `Product.Images` followed by `ProductRoot.RootImages`, unless `Product.ExcludeRootProductImages = true` hides the root gallery for that variant.

## Shipping Restrictions

You can limit how a product ships at both the variant and root levels:

| Setting | Level | Behavior |
|---------|-------|----------|
| `ShippingRestrictionMode.None` | `Product` | Uses eligible shipping options from assigned warehouses (or `Product.ShippingOptions`) |
| `ShippingRestrictionMode.AllowList` | `Product` | Restricts the variant to `Product.AllowedShippingOptions` only |
| `ShippingRestrictionMode.ExcludeList` | `Product` | Allows base options minus `Product.ExcludedShippingOptions` |
| `AllowExternalCarrierShipping = false` | `ProductRoot` | Blocks dynamic carrier providers (**FedEx**, **UPS**, **DHL Express**, **EasyPost**, **Shipmondo**) for the entire shipping group so only flat-rate options apply (default: `true`) |

## Property Reference

| Concern | `ProductRoot` ([source](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Models/ProductRoot.cs)) | `Product` ([source](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Models/Product.cs)) |
|---------|-------------|-----------|
| **Identity** | `Id`, `RootName`, `RootUrl` | `Id`, `ProductRootId`, `Default`, `Name`, `Url`, `Sku`, `Gtin`, `SupplierSku` |
| **Pricing** | - | `Price` (net store currency), `CostOfGoods`, `PreviousPrice`, `OnSale` |
| **Availability & Stock** | `ProductRootWarehouses` (priority) | `AvailableForPurchase`, `CanPurchase`, `ProductWarehouses` (stock), `TotalStock` |
| **Tax & Classification** | `TaxGroupId`, `ProductTypeId`, `Collections` | Inherited from root; `Filters` assigned per variant |
| **Options** | `ProductOptions` (variant + add-on) | `VariantOptionsKey` (comma-separated option value IDs) |
| **Media & Content** | `RootImages`, `Description`, `ViewAlias`, `ElementTypeAlias`, `ElementPropertyData` | `Images`, `ExcludeRootProductImages` |
| **SEO & Feeds** | `PageTitle`, `MetaDescription`, `CanonicalUrl`, `OpenGraphImage`, `NoIndex`, `GoogleShoppingFeedCategory`, `ShoppingFeedBrand`, `ShoppingFeedCondition` | `RemoveFromFeed`, variant feed overrides (`ShoppingFeed*`) |
| **Shipping & Packages** | `IsDigitalProduct`, `AllowExternalCarrierShipping` (default `true`), `DefaultPackageConfigurations` | `ShippingRestrictionMode`, `ShippingOptions`, `AllowedShippingOptions`, `ExcludedShippingOptions`, `PackageConfigurations`, `HsCode` |
| **Extensibility** | `ExtendedData` (`Dictionary<string, object>`) | - |

## Related Guides

- [Variants, Options, and Add-ons](./variants-and-options.md): variant matrices and non-variant add-on modifiers
- [Product Page Routing](./product-routing.md): virtual root-level URLs and view resolution
- [Building Product Views](./product-views.md): Razor templates, pricing, stock badges, and add-to-basket
- [Digital Products](./digital-products.md): downloadable files, signed tokens, and auto-completion
- [Product Collections](./collections-and-categories.md): organizing products into categories
- [Inventory and Stock](./inventory-and-stock.md): per-warehouse stock reservation and allocation
- [Product Import / Export (CSV)](./product-import-export.md): Shopify-compatible CSV imports and bulk exports
