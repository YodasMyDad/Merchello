namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Request payload to add product roots to a manual collection.
/// </summary>
public class AddCollectionProductsDto
{
    public List<Guid> ProductRootIds { get; set; } = [];
}
