---
description: Classify products into logical product types for catalog organization, filtering, and storefront view selection.
---

# Product Types

Product types classify `ProductRoot` entities into logical groups such as `"Clothing"`, `"Electronics"`, or `"Gift Cards"`.

## Model

`ProductType` has three scalar properties plus a `Products` navigation collection:

| Property | Description |
|----------|-------------|
| `Id` (`Guid`) | Unique identifier |
| `Name` (`string?`) | Display name (e.g., `"Clothing"`) |
| `Alias` (`string?`) | Unique URL-friendly slug auto-generated via `SlugHelper` (e.g., `"clothing"`) |

## Service API (`IProductTypeService`)

| Method | Behavior |
|--------|----------|
| `CreateProductType(name, ct)` | Generates a unique slug alias; returns an error if the alias already exists |
| `UpdateProductType(id, name, ct)` | Updates `Name` and regenerates `Alias`; rejects conflicting aliases |
| `DeleteProductType(id, ct)` | Deletes only if unassigned; otherwise returns an error citing assigned product count |
| `GetProductTypes(ct)` | Returns all `ProductType` records ordered alphabetically by `Name` |
| `GetProductTypesByIds(ids, ct)` | Batch-loads product types by ID (used by value converters) |

```csharp
// Create (auto-generates Alias = "clothing")
var createResult = await productTypeService.CreateProductType("Clothing", cancellationToken);

// Update (regenerates Alias = "apparel")
var updateResult = await productTypeService.UpdateProductType(productTypeId, "Apparel", cancellationToken);

// Delete (fails if assigned to any ProductRoot)
var deleteResult = await productTypeService.DeleteProductType(productTypeId, cancellationToken);
// Error example: "Cannot delete product type 'Clothing' because it is assigned to 3 product(s)"

// List and batch load
var allTypes = await productTypeService.GetProductTypes(cancellationToken);
var selectedTypes = await productTypeService.GetProductTypesByIds([typeId1, typeId2], cancellationToken);
```

> **Warning:** You cannot delete a product type that is assigned to any `ProductRoot`. Reassign those products first.

## Querying Products by Type

Filter by `ProductTypeKey` or `ProductTypeKeys` in `ProductQueryParameters`:

```csharp
var singleType = await productService.QueryProducts(new ProductQueryParameters
{
    ProductTypeKey = productTypeId
});

var multipleTypes = await productService.QueryProducts(new ProductQueryParameters
{
    ProductTypeKeys = [typeId1, typeId2]
});
```

> **Note:** Although `ProductQueryParameters` defines a `ProductTypeAlias` property, `IProductService.QueryProducts()` currently evaluates only `ProductTypeKey` and `ProductTypeKeys`. To filter starting from an alias, look up the matching ID from `IProductTypeService.GetProductTypes()` first.

## Next Steps

- [Products Overview](./products-overview.md) -- assigning `ProductTypeId` when creating products
- [Product Collections](./collections-and-categories.md) -- grouping products across multiple categories
