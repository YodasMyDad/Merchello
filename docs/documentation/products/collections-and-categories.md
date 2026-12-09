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

## Product Collections

### Model & Service API (`IProductCollectionService`)

```csharp
public class ProductCollection : IEquatable<ProductCollection>
{
    public Guid Id { get; set; }
    public string? Name { get; set; }
    public virtual ICollection<ProductRoot> Products { get; set; } = default!;
}
```

| Method | Purpose |
|--------|---------|
| `CreateProductCollection(name, ct)` | Create a new collection (`CrudResult<ProductCollection>`) |
| `UpdateProductCollection(id, name, ct)` | Rename a collection (`CrudResult<ProductCollection>`) |
| `DeleteProductCollection(id, ct)` | Delete a collection (`CrudResult<bool>`) |
| `GetProductCollections(ct)` | List all collections |
| `GetProductCollectionsWithCounts(ct)` | List collections with product counts (`ProductCollectionDto`) |
| `GetCollection(collectionId, ct)` | Fetch a single collection |
| `GetCollectionsByIds(collectionIds, ct)` | Batch load collections (used by value converters) |

Assign collections on `ProductRoot` via `IProductService.CreateProductRoot()` or `IProductService.UpdateProductRoot()` using `CollectionIds`:

```csharp
var result = await productService.CreateProductRoot(new CreateProductRootDto
{
    RootName = "Classic T-Shirt",
    CollectionIds = [collectionId1, collectionId2],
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
    OrderBy = ProductOrderBy.PriceAsc,
    CurrentPage = page,
    AmountPerPage = 12,
    AvailabilityFilter = ProductAvailabilityFilter.Available,
    NoTracking = true
});
```

- **Sort options (`ProductOrderBy`):** `PriceAsc`, `PriceDesc`, `ProductRoot`, `ProductRootDesc`, `Popularity` (optional `PopularityFromDate`/`PopularityToDate`), `DateCreated`, `DateUpdated`, `WarehousePriority` (requires `WarehouseId`).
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
