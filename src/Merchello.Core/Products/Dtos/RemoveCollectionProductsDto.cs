namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Request payload to remove product roots from a manual collection.
/// </summary>
public class RemoveCollectionProductsDto
{
    public List<Guid> ProductRootIds { get; set; } = [];
}
