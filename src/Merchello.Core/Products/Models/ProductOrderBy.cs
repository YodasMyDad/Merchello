namespace Merchello.Core.Products.Models;

public enum ProductOrderBy
{
    PriceAsc,
    PriceDesc,
    ProductRoot,
    Popularity,
    DateCreated,
    DateUpdated,
    /// <summary>
    /// Order by warehouse priority. Only applies when WarehouseId filter is set.
    /// </summary>
    WarehousePriority,
    ProductRootDesc,
    /// <summary>
    /// Order by manual collection Featured sort order (<see cref="ProductRootCollection.SortOrder"/>).
    /// Only applies when a single collection ID is filtered.
    /// </summary>
    Featured
}
