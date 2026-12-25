---
description: Understand Merchello's two-level ProductRoot and Product data model, product URLs, storefront queries, shipping restrictions, and how to create simple, variant, add-on, and digital products.
---

# Products Overview

Merchello models every catalog item with a two-level hierarchy: a **`ProductRoot`** for shared parent settings (name, URL slug, tax group, description, root gallery, collections, SEO, options) and one or more **`Product`** rows for purchasable SKUs (SKU, net price, sale price, per-warehouse stock, variant images). Even a single-SKU product has 1 `ProductRoot` and 1 default `Product` (`Default = true`).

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

## Product Shapes

| Shape | Model | Example |
| --- | --- | --- |
| **Simple** | 1 `ProductRoot` + 1 default `Product` (no variant options) | Ceramic mug, book |
| **Variant** | 1 `ProductRoot` + N `Product` variants from `IsVariant = true` options | Apparel (colour × size) |
| **With add-ons & custom inputs** | Simple/variant + `IsVariant = false` options (`PriceAdjustment`, `CostAdjustment`, `SkuSuffix`, text/date/file uploads) | Gift wrap (+£4.99), engraving, artwork upload |
| **Digital** | `IsDigitalProduct = true`, 1 default `Product`, no warehouses/shipping, add-ons only, member account required | Ebooks, software licenses, audio |
| **Bundle / Kit** | `IsBundle = true` with `ProductBundleComponent` rows (`PrePacked` or `ExplodeComponents` floor stock) | Gift sets, starter packs ([Bundles](bundles.md)) |
| **Subscription** | Recurring billing cadence (`Daily`/`Weekly`/`Monthly`/`Yearly`, optional trial) or Subscribe & Save selling plans across Stripe, PayPal, Braintree | Coffee club, SaaS seat ([Subscriptions](subscriptions.md)) |

## Merchant Setup (Backoffice First)

1. Open **Merchello → Catalog & Marketing → Products** and click **Add Product** (or import in bulk via [DataSync Import & Export](./product-import-export.md)).
2. On the **Details** tab, set the **Name**, **Tax Group**, **Product Type**, **Collections**, **Status** (`Draft`, `Active`, or `Archived` with optional publish/unpublish dates), **Vendor**, **Tags**, and **Description**.
3. Configure **Options** (variant options generate SKUs; non-variant options add extras or personalization inputs), **Variants / Pricing & Stock** (SKU, price, optional scheduled sale dates, and per-warehouse inventory), **Media**, and **SEO**.
4. Save to publish the virtual storefront route (`/{RootUrl}`) and automatically sync search indexes and Smart Collections.

## Publishing Lifecycle & Scheduling (`ProductStatus`)

Every `ProductRoot` tracks its publishing state (`ProductRoot.Status`) and optional schedule window (`PublishAtUtc`, `UnpublishAtUtc`):

| `ProductStatus` | Value | Visibility |
| --- | :---: | --- |
| **`Draft`** | `0` | Hidden from storefront catalog, virtual routes, and search; auto-promotes to `Active` when `PublishAtUtc <= nowUtc` |
| **`Active`** *(default)* | `10` | Live on storefront while `IsCurrentlyPublished()` is `true` (`PublishAtUtc <= now` and `UnpublishAtUtc > now`) |
| **`Archived`** | `20` | Removed from storefront and search index (also auto-set when `UnpublishAtUtc <= nowUtc`) |

`ProductPublishingScheduleJob` polls every minute (`HostedServiceRuntimeGate`), transitioning scheduled products between `Draft` → `Active` and `Active` → `Archived`, detecting scheduled sale window transitions (`SaleStartUtc` / `SaleEndUtc`), invoking `IProductSearchService.IndexProductAsync` / `RemoveProductAsync`, refreshing affected Smart Collections, and invalidating `Constants.CacheTags.Catalog` and `Constants.CacheTags.Search`.

A schedule date is used once. When someone puts a product back to `Draft`, or changes the end date of a draft, a publish date that has already passed is removed, and the Backoffice says so. The product stays in `Draft` until it is published or scheduled again. In the same way, setting an `Archived` product back to `Active` removes an unpublish date that has already passed.

These dates are never removed:

- a future date
- a new date. A draft given a different publish date in the past goes live on the next run of the job
- a date the job is about to act on, for example because the site was offline when it passed

Sending the same save again changes nothing: a removed date is remembered, so an integration that repeats `Draft` with the old `publishAtUtc` does not publish the product, even if someone published it by hand in between. The removed date is forgotten only when a different date is set. Unpublish dates work the same way.

### Scheduled Price Sales (`SaleStartUtc` / `SaleEndUtc`)

Every product variant (`Product`) supports optional UTC sale window timestamps (`SaleStartUtc` and `SaleEndUtc`) alongside `OnSale` and `PreviousPrice` (the regular / compare-at price):

- **Instant UTC boundary accuracy:** `ProductSalePricingExtensions.GetEffectiveSalePricing()` evaluates `OnSale`, `Price`, `PreviousPrice`, `SaleStartUtc`, and `SaleEndUtc` immediately at runtime across storefront pricing, checkout/baskets, price freezes, invoice editing, Razor/Lit widgets, upsells, and search—so a flash sale activates on the exact second `SaleStartUtc` arrives and automatically reverts to `PreviousPrice` when `SaleEndUtc` passes without waiting for a cron tick.
- **Product Feeds (`sale_price_effective_date`):** Google, Meta, TikTok, and Pinterest feeds automatically emit ISO-8601 `sale_price_effective_date` ranges for active scheduled sales.
- **Backoffice status indicator:** Editing a variant displays a live **Scheduled**, **Active (-X%)**, or **Ended** badge with one-click **Clear** controls.

## Product URLs & Storefront Querying

Products serve directly at root-level virtual URLs without Umbraco content nodes (`/{RootUrl}` for default variant, `/{RootUrl}/{VariantUrl}` for specific variants; auto-generated via `SlugHelper` — see [Product Page Routing](./product-routing.md)).

Query catalogs via `IProductService.QueryProducts(ProductQueryParameters)`:

```csharp
var results = await productService.QueryProducts(new ProductQueryParameters
{
    CollectionIds = [collectionId], FilterKeys = selectedFilters, MinPrice = 10m, MaxPrice = 100m,
    OrderBy = ProductOrderBy.PriceAsc, CurrentPage = 1, AmountPerPage = 12,
    AvailabilityFilter = ProductAvailabilityFilter.Available, NoTracking = true
}, cancellationToken);
```

- **Collapsing:** `AllVariants = false` (default) returns one row per `ProductRoot` (default variant); with `FilterKeys`, collapses to one matching variant per root. Use `QueryProductsSummary()` for lightweight listing DTOs without navigation graphs.
- **Products list (`QueryProductsSummary()`):** returns one row per product. A search, stock status, price range or filter finds the product when **any** of its variants matches; the row shows the default variant.
- **Additional filters:** `ProductTypeAlias`, `Vendor`, `Tag`, `StockStatusFilter` (`LowStock` uses Store `LowStockThreshold`, default `5`, when unspecified).
- **Headless / Content Delivery API:** All five catalog pickers (`ProductPicker`, `CollectionPicker`, `ProductTypePicker`, `FilterGroupPicker`, `FilterValuePicker`) implement `IDeliveryApiPropertyValueConverter`, emitting cycle-free, public-safe DTOs (`DeliveryApiProductDto`, etc.) excluding merchant-private fields (`CostOfGoods`, `SupplierSku`). See [Headless & SPA Guide](../getting-started/headless-spa-guide.md).

## Catalog Operations: Vendors, Tags, Cloning & Bulk Editing

Merchello provides built-in merchant catalog operations across both Backoffice and Admin API (`/umbraco/api/v1`):

- **First-class Vendor & Normalized Product Tags:** `ProductRoot.Vendor` (`nvarchar(200)`, indexed) and normalized `ProductTag` / `ProductRootTag` tables power autocomplete inputs, Products list filtering (`GET /products?vendor=&tag=`), `GET /products/vendors`, `GET /products/tags`, reporting breakdowns, headless catalog DTOs, and Shopify/CSV DataSync. Legacy `ExtendedData` vendor/tag entries are automatically and idempotently backfilled at startup.
- **Product Cloning (`POST /products/{id}/clone`):** Deep-clones a `ProductRoot`, its options/values (remapping `VariantOptionsKey` to fresh option value IDs), variants, packages, warehouse links (defaulting stock to `0`, or copying current stock with movement ledger entries when `zeroStock = false`), collections, tags, filters, bundle components, shipping restrictions, and media into `ProductStatus.Draft` with guaranteed-unique SKUs and URL slugs. Available from both the Products list toolbar and the Product Detail footer.
- **Cross-Product Bulk Edit (`POST /products/bulk-edit`):** Updates up to 200 selected products in a single batch—changing publishing `Status`, `TaxGroupId`, setting/clearing `Vendor`, adjusting variant `Price` and compare-at `PreviousPrice`/`OnSale` (fixed, amount, percentage, or copy current price), and adding/removing tags, collections, and warehouses (with active-store isolation).
- **Inline Variants Grid:** On multi-variant products, edit SKU, Price, and per-warehouse Stock directly in the **Variants** tab with batch Save/Discard without opening each variant individually.

- **Clearing a field:** In the Admin API, a field that you leave out stays as it is, and an empty text (`""`) removes the value. A cleared product URL is made again from the product name, because a product without a URL has no page.

## Creating Products, Classification & Media

Manage products in **Merchello → Catalog & Marketing → Products**, via [DataSync Import / Export](./product-import-export.md), or in code through [`IProductService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Services/Interfaces/IProductService.cs) (never `new ProductRoot { ... }`, so slugs, variant keys, notifications, and invariants stay valid):

```csharp
var createResult = await productService.CreateProductRoot(new CreateProductRootDto
{
    RootName = "Classic Cotton Tee", TaxGroupId = taxGroup.Id, ProductTypeId = productType.Id,
    CollectionIds = [collectionId], WarehouseIds = [warehouseId],
    DefaultVariant = new CreateVariantDto
    {
        Name = "Classic Cotton Tee", Sku = "CLASSIC-TEE", Price = 29.99m, CostOfGoods = 12.00m,
        AvailableForPurchase = true, CanPurchase = true
    }
}, cancellationToken);
// Then call SaveProductOptions() to generate a variant matrix or add-ons.
```

- **Tax Groups & Product Types:** Every `ProductRoot` requires `TaxGroupId` (propagated to `LineItem`/`Order`/`Invoice`) and optionally assigns a `ProductTypeId` via `IProductTypeService` ([Product Types & Collections](./collections-and-categories.md#product-types)).
- **Images:** Stored as Umbraco media GUID strings and resolved via `.ToMedia(MediaCache)`. Views merge `Product.Images` followed by `ProductRoot.RootImages` unless `Product.ExcludeRootProductImages = true`.

## Shipping Restrictions

| Setting | Level | Behavior |
| --- | --- | --- |
| `ShippingRestrictionMode.None` | `Product` | Uses eligible warehouse shipping options (or `Product.ShippingOptions`) |
| `ShippingRestrictionMode.AllowList` | `Product` | Restricts variant to `Product.AllowedShippingOptions` only |
| `ShippingRestrictionMode.ExcludeList` | `Product` | Base options minus `Product.ExcludedShippingOptions` |
| `AllowExternalCarrierShipping = false` | `ProductRoot` | Blocks dynamic carriers (FedEx, UPS, DHL, EasyPost, Shipmondo) for the entire shipping group (default `true`) |

## Property Reference

| Concern | `ProductRoot` ([source](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Models/ProductRoot.cs)) | `Product` ([source](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Models/Product.cs)) |
| --- | --- | --- |
| **Identity & Lifecycle** | `Id`, `RootName`, `RootUrl`, `Status`, `PublishAtUtc`, `UnpublishAtUtc`, `Vendor` | `Id`, `ProductRootId`, `Default`, `Name`, `Url`, `Sku`, `Gtin`, `SupplierSku`, `IsPreOrder`, `ExpectedReleaseDateUtc` |
| **Pricing & Sales** | - | `Price` (net store currency), `CostOfGoods`, `PreviousPrice`, `OnSale`, `SaleStartUtc`, `SaleEndUtc` |
| **Availability & Stock** | `ProductRootWarehouses` (priority) | `AvailableForPurchase`, `CanPurchase`, `ProductWarehouses` *(incl. `AllowBackorder`, `BackorderLimit`; total stock is computed from `ProductWarehouses` rather than stored as a column)* |
| **Bundles & Subscriptions** | `IsSubscriptionProduct`, `SubscriptionBillingInterval`, `SubscriptionBillingIntervalCount`, `SubscriptionTrialDays`, `ProductRootSellingPlanGroups` | `IsBundle`, `BundleFulfilmentMode`, `BundleComponents` |
| **Tax & Classification** | `TaxGroupId`, `ProductTypeId`, `Collections`, `ProductRootTags` | Inherited from root; `Filters` per variant |
| **Options** | `ProductOptions` (variant + add-on) | `VariantOptionsKey` (comma-separated option value IDs) |
| **Media & Content** | `RootImages`, `Description`, `ViewAlias`, `ElementTypeAlias`, `ElementPropertyData` | `Images`, `ExcludeRootProductImages` |
| **SEO & Feeds** | `PageTitle`, `MetaDescription`, `CanonicalUrl`, `OpenGraphImage`, `NoIndex`, `GoogleShoppingFeedCategory`, `ShoppingFeedBrand`, `ShoppingFeedCondition` | `RemoveFromFeed`, variant feed overrides (`ShoppingFeed*`) |
| **Shipping & Packages** | `IsDigitalProduct`, `AllowExternalCarrierShipping` (`true`), `DefaultPackageConfigurations` | `ShippingRestrictionMode`, `ShippingOptions`, `AllowedShippingOptions`, `ExcludedShippingOptions`, `PackageConfigurations`, `HsCode` |
| **Extensibility** | `ExtendedData` (`Dictionary<string, object>`) | - |

## Related Guides

- [Variants, Options, and Add-ons](./variants-and-options.md) · [Product Reviews & Ratings](./product-reviews.md)
- [Product Page Routing](./product-routing.md) · [Building Product Views](./product-views.md)
- [Digital Products](./digital-products.md) · [Product Types & Collections](./collections-and-categories.md)
- [Inventory and Stock](./inventory-and-stock.md) · [Product Import / Export (DataSync)](./product-import-export.md)
