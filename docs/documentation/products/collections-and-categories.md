---
description: Classify products with single-assignment Product Types and organize them into many-to-many Collections for storefront categories, filtering, and merchandising.
---

# Product Types & Collections

Merchello provides two complementary ways to organize `ProductRoot` entities:

- **Product Types** (many-to-one): classify each `ProductRoot` into a single logical type (e.g., `"Clothing"`, `"Electronics"`, `"Gift Cards"`) via `ProductRoot.ProductTypeId`.
- **Collections** (many-to-many): group `ProductRoot` entities into browsable categories (e.g., `"T-Shirts"`, `"Summer Sale"`, `"New Arrivals"`) without duplicating data; variants inherit their root's collection memberships.

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/clothing</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Storefront Collection Category Page](../assets/screenshots/storefront-category.png){ loading=lazy }

<figcaption><strong>Collection Category Page:</strong> Link an Umbraco Category document type to any Merchello collection with the Collection Picker property editor to power filtered product listings.</figcaption>
</figure>

## Product Types

### Model & Service API (`IProductTypeService`)

`ProductType` has three scalar properties plus a `Products` navigation collection:

| Property | Description |
|----------|-------------|
| `Id` (`Guid`) | Unique identifier |
| `Name` (`string?`) | Display name (e.g., `"Clothing"`) |
| `Alias` (`string?`) | Unique URL-friendly slug auto-generated via `SlugHelper` (e.g., `"clothing"`) |

| Method | Behavior |
|--------|----------|
| `CreateProductType(name, ct)` | Generates a unique slug alias; returns an error if the alias already exists |
| `UpdateProductType(id, name, ct)` | Updates `Name` and regenerates `Alias`; rejects conflicting aliases |
| `DeleteProductType(id, ct)` | Deletes only if unassigned; otherwise returns an error citing assigned product count |
| `GetProductTypes(ct)` | Returns all `ProductType` records ordered alphabetically by `Name` |
| `GetProductTypesByIds(ids, ct)` | Batch-loads product types by ID (used by value converters) |

```csharp
var created = await productTypeService.CreateProductType("Clothing", ct);              // Alias = "clothing"
var updated = await productTypeService.UpdateProductType(typeId, "Apparel", ct);       // Alias = "apparel"
var deleted = await productTypeService.DeleteProductType(typeId, ct);                  // Fails if assigned to any ProductRoot
var allTypes = await productTypeService.GetProductTypes(ct);
var selectedTypes = await productTypeService.GetProductTypesByIds([typeId1, typeId2], ct);
```

!!! warning "Cannot delete assigned product types"
    `DeleteProductType` rejects deletion if any `ProductRoot` references the type (e.g., `"Cannot delete product type 'Clothing' because it is assigned to 3 product(s)"`). Reassign those products first.

### Querying Products by Type

Filter `ProductQueryParameters` by `ProductTypeKey`, `ProductTypeKeys`, or `ProductTypeAlias`:

```csharp
var singleType = await productService.QueryProducts(new ProductQueryParameters { ProductTypeKey = typeId });
var multipleTypes = await productService.QueryProducts(new ProductQueryParameters { ProductTypeKeys = [typeId1, typeId2] });
var byAlias = await productService.QueryProducts(new ProductQueryParameters { ProductTypeAlias = "digital-product" });
```

## Product Collections (Manual & Automated Smart Collections)

Collections group `ProductRoot` entities into browsable categories and merchandising shelves. Every collection supports rich metadata (`Slug`, `Description`, `ImageMediaKey`), SEO fields (`PageTitle`, `MetaDescription`, `NoIndex`), a configurable `DefaultSortOrder` (including manual `"Featured"` merchandising order), multi-language collection name localization (`ProductCollectionTranslation` localizes `Name` per Umbraco culture), and either **Manual** curation or **Automated (Smart)** rule-based membership.

### Merchant Setup (Backoffice First)

1. Open **Merchello → Catalog & Marketing → Products → Collections** and click **Create Collection**.
2. Enter the collection **Name**, optional custom **Slug**, **Description**, **Cover Image**, **SEO** metadata (`PageTitle`, `MetaDescription`, `NoIndex`), and **Default Sort Order**.
3. Choose **Manual** or **Automated (Smart)** collection type:
   - **Manual:** Click **Add Products** to curate products via the Product Picker (or assign the collection directly inside the Product Editor).
   - **Automated (Smart):** Choose **All conditions (`AND`)** or **Any condition (`OR`)**, build one or more rules in the rule builder, and click **Preview Matching Products** to verify the live match count and sample items before saving. Click **Refresh** anytime to re-evaluate membership on demand.
4. Set **Featured** merchandising order by dragging rows or using the reorder controls—supported on both Manual and Automated collections.
5. In the **Product Editor's Collection Picker**, rule-managed collections display a read-only **`Automated`** badge so editors immediately see which memberships are managed by rules (and Cross-Product Bulk Edit skips automated collections automatically).

### Backoffice Collections REST API (`ProductsApiController`)

Base path: `/umbraco/api/v1/products/collections` (protected by `Catalog.Read`, `Catalog.Write`, or `Catalog.Delete` plus global catalog authorization on global create/update/delete/refresh):

| Method | Route | Permission | Purpose |
| --- | --- | --- | --- |
| `GET` | `/products/collections` | `Catalog.Read` | List collections with store-scoped product counts |
| `GET` | `/products/collections/{id:guid}` | `Catalog.Read` | Fetch full `ProductCollectionDetailDto` including rules & metadata |
| `POST` | `/products/collections` | `Catalog.Write` | Create a Manual or Automated collection |
| `PUT` | `/products/collections/{id:guid}` | `Catalog.Write` | Update metadata, SEO, default sort, type, or rules |
| `DELETE` | `/products/collections/{id:guid}` | `Catalog.Delete` | Delete a collection and its membership rows |
| `GET` | `/products/collections/{id:guid}/products` | `Catalog.Read` | Paginated, searchable products inside a collection (`?page=&pageSize=&search=&sortOrder=`) |
| `POST` | `/products/collections/{id:guid}/products` | `Catalog.Write` | Add products to a Manual collection |
| `DELETE` | `/products/collections/{id:guid}/products` | `Catalog.Write` | Bulk-remove products from a Manual collection |
| `DELETE` | `/products/collections/{id:guid}/products/{productRootId:guid}` | `Catalog.Write` | Remove a single product from a Manual collection |
| `PUT` | `/products/collections/{id:guid}/products/reorder` | `Catalog.Write` | Persist `"Featured"` merchandising `SortOrder` |
| `POST` | `/products/collections/preview-rules` | `Catalog.Read` | Live dry-run preview of Automated rule conditions before saving |
| `POST` | `/products/collections/{id:guid}/refresh` | `Catalog.Write` | Trigger an immediate membership re-evaluation on an Automated collection |

### Model & Service API (`IProductCollectionService` & `ISmartCollectionService`)

```csharp
public class ProductCollection : IEquatable<ProductCollection>
{
    public Guid Id { get; set; }
    public string? Name { get; set; }
    public string? Slug { get; set; }
    public string? Description { get; set; }
    public Guid? ImageMediaKey { get; set; }
    public string? PageTitle { get; set; }
    public string? MetaDescription { get; set; }
    public bool NoIndex { get; set; }
    public CollectionSortOrder DefaultSortOrder { get; set; } = CollectionSortOrder.Featured;
    public CollectionType CollectionType { get; set; } = CollectionType.Manual;
    public CollectionRuleMatchMode RuleMatchMode { get; set; } = CollectionRuleMatchMode.All;
    public List<CollectionRule>? Rules { get; set; }
    public DateTime? LastEvaluatedAtUtc { get; set; }
    public DateTime? DateCreatedUtc { get; set; }
    public DateTime? DateUpdatedUtc { get; set; }
    public virtual ICollection<ProductRoot> Products { get; set; } = default!;
    public virtual ICollection<ProductRootCollection> ProductRootCollections { get; set; } = [];
}
```

Memberships are stored in `merchelloProductRootCollections` (`ProductRootCollection`) with `SortOrder` (used for `"Featured"` ordering) and `IsAutomatic` (`true` for rule-managed rows). Both Manual and Automated collections are stored in the same indexed join table, ensuring O(1) storefront reads.

| Method | Purpose |
|--------|---------|
| `CreateCollectionAsync(parameters, ct)` | Create a Manual or Automated collection with metadata, SEO, default sort, and rules (auto-generates unique `Slug` if omitted and immediately materializes Automated memberships) |
| `UpdateCollectionAsync(parameters, ct)` | Update metadata, SEO, default sort, or switch between Manual and Automated (switching Automated → Manual retains existing products as manual rows) |
| `CreateProductCollection(name, ct)` / `UpdateProductCollection(id, name, ct)` | Backward-compatible shorthand helpers (renaming preserves existing metadata, slug, and rules) |
| `DeleteProductCollection(id, ct)` | Delete a collection and its memberships (`CrudResult<bool>`) |
| `GetProductCollections(ct)` / `GetProductCollectionsWithCounts(ct)` | List collections or rich summaries (`ProductCollectionDto`) with store-scoped product counts |
| `GetCollection(collectionId, ct)` / `GetCollectionDetailAsync(collectionId, ct)` | Fetch a collection entity or full `ProductCollectionDetailDto` |
| `GetCollectionBySlugAsync(slug, ct)` | Case-insensitive slug lookup (with legacy generated-slug fallback for pre-upgrade rows) |
| `GetCollectionsByIds(collectionIds, ct)` | Batch load collections (used by value converters & Delivery API `DeliveryApiCollectionDto`) |
| `GetCollectionProductsAsync(parameters, ct)` | Paginated, searchable, store-scoped product listing inside a collection honoring `DefaultSortOrder` or an explicit `CollectionSortOrder` |
| `AddProductsToCollectionAsync(id, productRootIds, ct)` | Append products to a Manual collection (rejected for Automated collections) |
| `RemoveProductsFromCollectionAsync(id, productRootIds, ct)` | Remove products from a Manual collection (rejected for Automated collections) |
| `ReorderCollectionProductsAsync(id, orderedProductRootIds, ct)` | Persist manual `"Featured"` `SortOrder` (supported on both Manual and Automated collections) |

### Automated (Smart) Collection Rules

Configure `CollectionType = CollectionType.Automated` with `RuleMatchMode.All` (`AND`) or `RuleMatchMode.Any` (`OR`) and one or more `CollectionRule` conditions:

| Rule Field (`CollectionRuleField`) | Supported Operators (`CollectionRuleOperator`) | Value Format / Behavior |
|---|---|---|
| `Price`, `CompareAtPrice` | `Equals`, `NotEquals`, `GreaterThan`, `LessThan` | Non-negative decimal (matches across product variants) |
| `OnSale`, `InStock` | `Equals`, `NotEquals` | `"true"` or `"false"` (`InStock` includes `ExplodeComponents` bundle stock checks) |
| `Tag`, `Vendor`, `ProductType`, `Title` | `Equals`, `NotEquals`, `Contains`, `StartsWith` | Case-insensitive text (`ProductType` matches ID, alias, or name) |
| `DateCreated` | `Equals`, `NotEquals`, `GreaterThan`, `LessThan` | Fixed ISO date (`YYYY-MM-DD`) or relative rolling days (`30d` / `-30d`) |

Use `ISmartCollectionService` to validate/preview rules before saving or trigger an on-demand refresh:

```csharp
var preview = await smartCollectionService.PreviewRulesAsync(
    CollectionRuleMatchMode.All,
    [
        new CollectionRule { Field = CollectionRuleField.OnSale, Operator = CollectionRuleOperator.Equals, Value = "true" },
        new CollectionRule { Field = CollectionRuleField.InStock, Operator = CollectionRuleOperator.Equals, Value = "true" }
    ],
    maxSampleItems: 12,
    cancellationToken: ct);

var created = await productCollectionService.CreateCollectionAsync(new CreateProductCollectionParameters
{
    Name = "In-Stock Sale",
    Description = "Automatically updated with discounted items currently ready to ship.",
    DefaultSortOrder = CollectionSortOrder.PriceAsc,
    CollectionType = CollectionType.Automated,
    RuleMatchMode = CollectionRuleMatchMode.All,
    Rules =
    [
        new CollectionRule { Field = CollectionRuleField.OnSale, Operator = CollectionRuleOperator.Equals, Value = "true" },
        new CollectionRule { Field = CollectionRuleField.InStock, Operator = CollectionRuleOperator.Equals, Value = "true" }
    ]
}, ct);
```

Automated memberships stay synchronized automatically via:

- **Real-time incremental sync (`SmartCollectionSyncNotificationHandler`, priority `1600`):** Re-evaluates affected products (and ancestor `ExplodeComponents` bundles) on `ProductCreated`, `ProductSaved`, and `Stock{Adjusted,Reserved,Allocated,Released}` notifications before search indexing (`2150`) and webhooks (`2200`).
- **Periodic cluster-safe reconciliation (`SmartCollectionReconciliationJob`):** Runs every 15 minutes on scheduling nodes to keep rolling `DateCreated` windows and any out-of-band changes aligned.

You can also manage Manual collection membership directly from `ProductRoot` via `IProductService.CreateProductRoot()` or `IProductService.UpdateProductRoot()` using `CollectionIds` (updating a product's manual collections preserves existing `Featured` sort orders and leaves Automated memberships untouched):

```csharp
var result = await productService.CreateProductRoot(new CreateProductRootDto
{
    RootName = "Classic T-Shirt",
    CollectionIds = [manualCollectionId1, manualCollectionId2],
    // TaxGroupId, ProductTypeId, DefaultVariant, ...
}, ct);
```

### Querying Products by Collection

```csharp
var products = await productService.QueryProducts(new ProductQueryParameters
{
    CollectionIds = [collectionId],
    FilterKeyGroups = selectedFilterGroups, // OR within group, AND across groups (or flat FilterKeys)
    Search = searchQuery,
    MinPrice = 10m,
    MaxPrice = 100m,
    OrderBy = ProductOrderBy.Featured,
    CurrentPage = page,
    AmountPerPage = 12,
    AvailabilityFilter = ProductAvailabilityFilter.Available,
    NoTracking = true
});
```

- **Sort options (`ProductOrderBy`):** `Featured` (uses collection `SortOrder` when `CollectionIds` is specified), `PriceAsc`, `PriceDesc`, `ProductRoot`, `ProductRootDesc`, `Popularity` (optional `PopularityFromDate`/`PopularityToDate`), `DateCreated`, `DateUpdated`, `WarehousePriority` (requires `WarehouseId`).
- **Collection default sort (`CollectionSortOrder`):** `Featured`, `BestSelling`, `TitleAsc`, `TitleDesc`, `PriceAsc`, `PriceDesc`, `Newest`, `Oldest`. Honored automatically by the Headless Storefront Catalog API (`GET /api/merchello/storefront/catalog/collections/{slug}/products`) and `<merchello-product-grid collection-slug="...">` whenever `sortBy` is omitted.
- **Availability (`ProductAvailabilityFilter`):** `All`, `Available` (`AvailableForPurchase && CanPurchase`), `Unavailable`.
- **Stock (`ProductStockStatusFilter`):** `StockStatusFilter` (`All`, `InStock`, `LowStock`, `OutOfStock`) with `LowStockThreshold` (defaults to store's configured `LowStockThreshold`, `5`).
- **Variant collapsing:** Returns default variants only unless `AllVariants = true`; when `FilterKeyGroups` or `FilterKeys` is set, collapses to one matching variant per root.
- **Collection price range:** SQL aggregation for price slider bounds without loading products:

```csharp
var (minPrice, maxPrice) = await productService.GetPriceRangeForCollection(collectionId);
```

### Building Category Pages

The starter site pairs an Umbraco `"Category"` document type (with a Merchello Collection Picker property) with [CategoryController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Category/Controllers/CategoryController.cs) and [Category.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Category.cshtml):

```csharp
public async Task<IActionResult> Category(
    Umbraco.Cms.Web.Common.PublishedModels.Category model,
    [FromQuery] List<Guid>? filterKeys = null,
    [FromQuery] decimal? minPrice = null,
    [FromQuery] decimal? maxPrice = null,
    [FromQuery] ProductOrderBy orderBy = ProductOrderBy.PriceAsc,
    [FromQuery] int page = 1)
{
    var collection = model.Value<IEnumerable<ProductCollection>>("collection")?.FirstOrDefault();
    if (collection == null) { model.ViewModel = new CategoryPageViewModel(); return CurrentTemplate(model); }

    var filterGroups = await productFilterService.GetFilterGroupsForCollection(collection.Id, cancellationToken);
    var priceRange = await productService.GetPriceRangeForCollection(collection.Id, cancellationToken);
    var products = await productService.QueryProducts(new ProductQueryParameters
    {
        CollectionIds = [collection.Id],
        FilterKeyGroups = BuildFilterKeyGroups(filterKeys, filterGroups),
        Search = search?.Trim(),
        MinPrice = minPrice, MaxPrice = maxPrice, OrderBy = orderBy,
        CurrentPage = Math.Max(1, page), AmountPerPage = 12,
        NoTracking = true, AvailabilityFilter = ProductAvailabilityFilter.Available
    }, cancellationToken);

    model.ViewModel = new CategoryPageViewModel
    {
        Products = products, FilterGroups = filterGroups, SelectedFilterKeys = filterKeys ?? [],
        CollectionId = collection.Id, CollectionName = collection.Name,
        MinPrice = minPrice, MaxPrice = maxPrice,
        PriceRangeMin = priceRange.MinPrice, PriceRangeMax = priceRange.MaxPrice,
        OrderBy = orderBy, CurrentPage = page, PageSize = 12
    };
    return CurrentTemplate(model);
}
```

For faceted filtering with `IProductFilterService` and swatch/checkbox rendering, see [Product Filters](./product-filters.md).

## Next Steps

- [Product Filters](./product-filters.md) -- faceted navigation and filter groups
- [Products Overview](./products-overview.md) -- full product data model and `ProductTypeId` assignment
- [Starter Site Walkthrough](../getting-started/starter-site-walkthrough.md) -- category page in context
- [Variants, Options, and Add-ons](./variants-and-options.md) -- variant options vs filters
