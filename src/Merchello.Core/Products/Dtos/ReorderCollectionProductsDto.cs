namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Request payload to persist explicit Featured sort order for products in a collection.
/// </summary>
public class ReorderCollectionProductsDto
{
    public List<Guid> OrderedProductRootIds { get; set; } = [];
}
