---
description: Configure faceted product filter groups and query filtered variants on storefront category pages.
---

# Product Filters

Product filters enable faceted browsing on category pages (such as Colour, Size, or Material). Filters use a two-level hierarchy managed in the backoffice or via `IProductFilterService`:

- **`ProductFilterGroup`** — facet heading (`Id`, `Name`, `SortOrder`, `Filters`).
- **`ProductFilter`** — selectable value (`Id`, `Name`, `SortOrder`, `HexColour`, `Image`, `ProductFilterGroupId`).

Filters are **many-to-many** with `Product` (variants).

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/clothing</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Faceted Category Filtering Sidebar](../assets/screenshots/storefront-category.png){ loading=lazy }

<figcaption><strong>Faceted Category Browsing:</strong> Collection-scoped Size checkboxes, Color hex swatches, and Price Range Slider powered by <code>IProductFilterService</code>.</figcaption>
</figure>

## Querying Products with Filters

Pass selected filter GUIDs via `ProductQueryParameters.FilterKeys`:

```csharp
var products = await productService.QueryProducts(new ProductQueryParameters
{
    CollectionIds = [collectionId],
    FilterKeys = selectedFilterIds,   // List<Guid>
    MinPrice = minPrice,
    MaxPrice = maxPrice,
    OrderBy = ProductOrderBy.PriceAsc,
    CurrentPage = page,
    AmountPerPage = 12,
    AvailabilityFilter = ProductAvailabilityFilter.Available
});
```

When `FilterKeys` is non-empty, `QueryProducts()` matches variants assigned **any** of the specified filter IDs and collapses results to one matching variant per `ProductRoot` (preferring the default variant).

## Collection-Scoped Filter Groups

Avoid rendering empty or irrelevant facets on category pages by calling `GetFilterGroupsForCollection()`, which returns only groups and filters assigned to purchasable (`AvailableForPurchase && CanPurchase`) variants in that collection, ordered by `SortOrder`:

```csharp
var filterGroups = await productFilterService.GetFilterGroupsForCollection(
    collectionId,
    cancellationToken);
```

## Category Page Integration

The starter site's [CategoryController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Category/Controllers/CategoryController.cs) binds filter IDs from the query string (keeping URLs shareable/bookmarkable), fetches price bounds, queries products, and loads relevant filter groups:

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
    if (collection == null) return CurrentTemplate(model);

    var priceRange = await productService.GetPriceRangeForCollection(collection.Id);
    var products = await productService.QueryProducts(new ProductQueryParameters
    {
        CollectionIds = [collection.Id],
        FilterKeys = filterKeys,
        MinPrice = minPrice,
        MaxPrice = maxPrice,
        OrderBy = orderBy,
        CurrentPage = page,
        AmountPerPage = 12,
        AvailabilityFilter = ProductAvailabilityFilter.Available
    });
    var filterGroups = await productFilterService.GetFilterGroupsForCollection(collection.Id);

    model.ViewModel = new CategoryPageViewModel
    {
        Products = products,
        FilterGroups = filterGroups,
        SelectedFilterKeys = filterKeys ?? [],
        PriceRangeMin = priceRange.MinPrice,
        PriceRangeMax = priceRange.MaxPrice
    };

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
