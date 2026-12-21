---
description: Configure faceted product filter groups and query filtered variants on storefront category pages.
---

# Product Filters

Product filters enable faceted browsing on category pages (such as Colour, Size, or Material). Filters use a two-level hierarchy managed in the backoffice or via `IProductFilterService`:

- **`ProductFilterGroup`:** facet heading (`Id`, `Name`, `SortOrder`, `Filters`).
- **`ProductFilter`:** selectable value (`Id`, `Name`, `SortOrder`, `HexColour`, `Image`, `ProductFilterGroupId`).

Filters are **many-to-many** with `Product` (variants). In the Backoffice, both single-variant and multi-variant products expose the **Filters** tab on the product editor: for multi-variant products, Merchello displays per-filter variant counts (with `Mixed` badges for partial assignments) and batch-applies only your staged add/remove changes across variants (`GET`/`PUT /umbraco/api/v1/products/{productRootId}/variant-filters`) without clobbering untouched per-variant filters.

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/clothing</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Faceted Category Filtering Sidebar](../assets/screenshots/storefront-category.png){ loading=lazy }

<figcaption><strong>Faceted Category Browsing:</strong> Collection-scoped Size checkboxes, Color hex swatches, and Price Range Slider powered by <code>IProductFilterService</code>.</figcaption>
</figure>

## Merchant Setup (Backoffice First)

1. Navigate to **Merchello → Catalog & Marketing → Products → Filters** and create **Filter Groups** (for example `Colour`, `Size`, `Material`), reordering groups as needed.
2. Add selectable **Filter Values** inside each group—optionally setting a `HexColour` (to render visual colour swatches automatically) or `Image`.
3. Open any product under **Merchello → Catalog & Marketing → Products**, switch to the **Filters** tab, and check the applicable values (on multi-variant products, Merchello displays per-filter counts and `Mixed` badges and applies only your staged add/remove changes across variants).
4. Visit any collection page to browse live collection-scoped facets automatically filtered to available products.

## Querying Products with Filters

`ProductQueryParameters` supports two filter modes:

- **`FilterKeyGroups` (`List<List<Guid>>?`) — Recommended for faceted category sidebars:** applies **OR within each group** (e.g., `Color: Black OR Navy`) and **AND across groups** (e.g., `Size: XS AND Color: Black`).
- **`FilterKeys` (`List<Guid>?`) — Flat OR matching:** matches variants assigned **any** of the supplied filter IDs.

```csharp
var products = await productService.QueryProducts(new ProductQueryParameters
{
    CollectionIds = [collectionId],
    FilterKeyGroups = selectedFilterGroups, // e.g. [[sizeXsId], [colorBlackId, colorNavyId]]
    Search = searchQuery,
    MinPrice = minPrice,
    MaxPrice = maxPrice,
    OrderBy = ProductOrderBy.PriceAsc,
    CurrentPage = page,
    AmountPerPage = 12,
    AvailabilityFilter = ProductAvailabilityFilter.Available
});
```

When either `FilterKeyGroups` or `FilterKeys` is non-empty, `QueryProducts()` collapses results to one matching variant per `ProductRoot` (preferring the default variant when it matches, otherwise selecting a matching variant so product cards can display the filtered colorway and link to that variant URL).

## Collection-Scoped Filter Groups

Avoid rendering empty or irrelevant facets on category pages by calling `GetFilterGroupsForCollection()`, which returns only groups and filters assigned to purchasable (`AvailableForPurchase && CanPurchase`) variants in that collection, ordered by `SortOrder`:

```csharp
var filterGroups = await productFilterService.GetFilterGroupsForCollection(
    collectionId,
    cancellationToken);
```

## Category Page Integration

The starter site's [CategoryController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Category/Controllers/CategoryController.cs) binds filter IDs, search terms, price bounds, sort order, and page from the query string (keeping URLs shareable/bookmarkable), groups selected filter IDs by `ProductFilterGroup` for `FilterKeyGroups` AND-across-groups filtering, and batch-loads product images and display context:

```csharp
public async Task<IActionResult> Category(
    Umbraco.Cms.Web.Common.PublishedModels.Category model,
    [FromQuery] List<Guid>? filterKeys = null,
    [FromQuery] decimal? minPrice = null,
    [FromQuery] decimal? maxPrice = null,
    [FromQuery] string? search = null,
    [FromQuery] ProductOrderBy orderBy = ProductOrderBy.PriceAsc,
    [FromQuery] int page = 1,
    CancellationToken cancellationToken = default)
{
    var collection = model.Value<IEnumerable<ProductCollection>>("collection")?.FirstOrDefault();
    if (collection == null) return CurrentTemplate(model);

    var filterGroups = await productFilterService.GetFilterGroupsForCollection(collection.Id, cancellationToken);
    var selectedFilterKeyGroups = BuildFilterKeyGroups(filterKeys, filterGroups);
    var priceRange = await productService.GetPriceRangeForCollection(collection.Id, cancellationToken);

    var products = await productService.QueryProducts(new ProductQueryParameters
    {
        CollectionIds = [collection.Id],
        FilterKeyGroups = selectedFilterKeyGroups,
        Search = search?.Trim(),
        MinPrice = minPrice,
        MaxPrice = maxPrice,
        OrderBy = orderBy,
        CurrentPage = Math.Max(1, page),
        AmountPerPage = 12,
        AvailabilityFilter = ProductAvailabilityFilter.Available
    }, cancellationToken);

    // Populate CategoryPageViewModel with products, filterGroups, activeFilters,
    // normalized price bounds, and batch-loaded product images...
    return CurrentTemplate(model);
}
```

## Rendering Filters in Views

The starter site renders facets via [ProductFiltersViewComponent.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Shared/Components/ProductFilters/ProductFiltersViewComponent.cs) and [Views/Shared/Components/ProductFilters/Default.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Shared/Components/ProductFilters/Default.cshtml). When every filter in a group defines `HexColour`, the view renders a colour swatch grid instead of checkboxes:

```html
@model ProductFiltersViewModel
@{
    bool IsColorGroup(ProductFilterGroup g) =>
        g.Filters.Any() && g.Filters.All(f => !string.IsNullOrEmpty(f.HexColour));
}

@foreach (var group in Model.FilterGroups.OrderBy(g => g.SortOrder))
{
    <div class="filter-group">
        <h6>@group.Name</h6>
        @foreach (var filter in group.Filters.OrderBy(f => f.SortOrder))
        {
            <label>
                <input type="checkbox"
                       value="@filter.Id"
                       @(Model.SelectedFilterKeys.Contains(filter.Id) ? "checked" : "") />
                @if (IsColorGroup(group))
                {
                    <span class="color-swatch" style="background-color: @filter.HexColour;"></span>
                }
                else
                {
                    @filter.Name
                }
            </label>
        }
    </div>
}
```

Invoke the component from your category view:

```html
@await Component.InvokeAsync("ProductFilters", new
{
    filterGroups = Model.ViewModel.FilterGroups,
    selectedFilterKeys = Model.ViewModel.SelectedFilterKeys
})
```

## Key Services

| Service | Methods | Purpose |
|---------|---------|---------|
| `IProductFilterService` | `GetFilterGroups()`, `GetFilterGroupsForCollection(collectionId)` | Load all groups or only groups active in a collection |
| `IProductFilterService` | `CreateFilterGroup`, `UpdateFilterGroup`, `DeleteFilterGroup`, `ReorderFilterGroups` | Manage filter groups |
| `IProductFilterService` | `CreateFilter`, `UpdateFilter`, `DeleteFilter`, `ReorderFilters` | Manage filters (`Name`, `HexColour`, `Image`, `SortOrder`) |
| `IProductFilterService` | `AssignFiltersToProduct(productId, filterIds)`, `GetFiltersForProduct(productId)` | Replace or read filters assigned to a variant |
| `IProductFilterService` | `GetFilterGroupsByIds`, `GetFiltersByIds` | Batch load for property value converters (both `FilterGroupPicker` and `FilterValuePicker` implement `IDeliveryApiPropertyValueConverter`, emitting `DeliveryApiFilterGroupDto` / `DeliveryApiFilterDto` for Umbraco's Content Delivery API) |
| `IProductService` | `QueryProducts(ProductQueryParameters)`, `GetPriceRangeForCollection(collectionId)` | Query filtered products and collection min/max price |

## Next Steps

- [Product Collections](./collections-and-categories.md) -- category pages and sorting
- [Products Overview](./products-overview.md) -- product root and variant hierarchy
