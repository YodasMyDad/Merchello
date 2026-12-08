---
description: Organize products into many-to-many collections for storefront category pages, navigation menus, and merchandising.
---

# Product Collections

Collections group `ProductRoot` entities into browsable categories (e.g., `"T-Shirts"`, `"Summer Sale"`, `"New Arrivals"`). The relationship is many-to-many: a product root can belong to multiple collections without duplicating data, and all of its variants inherit those collection memberships.

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/clothing</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Storefront Collection Category Page](../assets/screenshots/storefront-category.png){ loading=lazy }

<figcaption><strong>Collection Category Page:</strong> Link an Umbraco Category document type to any Merchello collection with the Collection Picker property editor to power filtered product listings.</figcaption>
</figure>

## Model and Service API

```csharp
public class ProductCollection : IEquatable<ProductCollection>
{
    public Guid Id { get; set; }
    public string? Name { get; set; }
    public virtual ICollection<ProductRoot> Products { get; set; } = default!;
}
```

Manage collections in the backoffice or via `IProductCollectionService`:

| Method | Purpose |
|--------|---------|
| `CreateProductCollection(name, ct)` | Create a new collection (`CrudResult<ProductCollection>`) |
| `UpdateProductCollection(id, name, ct)` | Rename a collection (`CrudResult<ProductCollection>`) |
| `DeleteProductCollection(id, ct)` | Delete a collection (`CrudResult<bool>`) |
| `GetProductCollections(ct)` | List all collections |
| `GetProductCollectionsWithCounts(ct)` | List collections with product counts (`ProductCollectionDto`) |
| `GetCollection(collectionId, ct)` | Fetch a single collection |
| `GetCollectionsByIds(collectionIds, ct)` | Batch load collections (used by value converters) |

Assign products to collections on `ProductRoot` via `IProductService.CreateProductRoot()` or `IProductService.UpdateProductRoot()` using `CollectionIds`:

```csharp
var result = await productService.CreateProductRoot(new CreateProductRootDto
{
    RootName = "Classic T-Shirt",
    CollectionIds = [collectionId1, collectionId2],
    // TaxGroupId, ProductTypeId, DefaultVariant, ...
}, cancellationToken);
```

## Querying Products by Collection

Query products with `IProductService.QueryProducts(ProductQueryParameters)`:

```csharp
var products = await productService.QueryProducts(new ProductQueryParameters
{
    CollectionIds = [collectionId],
    FilterKeyGroups = selectedFilterGroups, // OR within group, AND across groups (or use flat FilterKeys)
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
- **Availability filter (`ProductAvailabilityFilter`):** `All`, `Available` (`AvailableForPurchase && CanPurchase`), `Unavailable`.
- **Stock filter (`ProductStockStatusFilter`):** Filter stock levels separately via `StockStatusFilter` (`All`, `InStock`, `LowStock`, `OutOfStock`) with `LowStockThreshold` (defaults to the store's configured `LowStockThreshold`, `5` out of the box).
- **Variant collapsing:** Returns default variants only unless `AllVariants = true`; when `FilterKeyGroups` or `FilterKeys` is set, collapses to one matching variant per root.

### Collection Price Range

Get min/max prices via SQL aggregation for price slider bounds without loading products:

```csharp
var (minPrice, maxPrice) = await productService.GetPriceRangeForCollection(collectionId);
```

## Building Category Pages

The starter site implements category pages with an Umbraco `"Category"` document type containing a Merchello Collection Picker property, paired with [CategoryController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Category/Controllers/CategoryController.cs) and [Category.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Category.cshtml):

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
    if (collection == null)
    {
        model.ViewModel = new CategoryPageViewModel();
        return CurrentTemplate(model);
    }

    var filterGroups = await productFilterService.GetFilterGroupsForCollection(collection.Id, cancellationToken);
    var priceRange = await productService.GetPriceRangeForCollection(collection.Id, cancellationToken);
    var products = await productService.QueryProducts(new ProductQueryParameters
    {
        CollectionIds = [collection.Id],
        FilterKeyGroups = BuildFilterKeyGroups(filterKeys, filterGroups),
        Search = search?.Trim(),
        MinPrice = minPrice,
        MaxPrice = maxPrice,
        OrderBy = orderBy,
        CurrentPage = Math.Max(1, page),
        AmountPerPage = 12,
        NoTracking = true,
        AvailabilityFilter = ProductAvailabilityFilter.Available
    }, cancellationToken);

    model.ViewModel = new CategoryPageViewModel
    {
        Products = products,
        FilterGroups = filterGroups,
        SelectedFilterKeys = filterKeys ?? [],
        CollectionId = collection.Id,
        CollectionName = collection.Name,
        MinPrice = minPrice,
        MaxPrice = maxPrice,
        PriceRangeMin = priceRange.MinPrice,
        PriceRangeMax = priceRange.MaxPrice,
        OrderBy = orderBy,
        CurrentPage = page,
        PageSize = 12
    };

    return CurrentTemplate(model);
}
```

For faceted filtering with `IProductFilterService` and swatch/checkbox rendering, see [Product Filters](./product-filters.md).

## Next Steps

- [Product Filters](./product-filters.md) -- faceted navigation and filter groups
- [Products Overview](./products-overview.md) -- full product data model
- [Starter Site Walkthrough](../getting-started/starter-site-walkthrough.md) -- category page in context
- [Variants, Options, and Add-ons](./variants-and-options.md) -- variant options vs filters
