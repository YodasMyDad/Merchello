namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Result of adding or removing products from a collection.
/// </summary>
public class CollectionProductMutationResultDto
{
    public int AffectedCount { get; set; }

    public int TotalProductCount { get; set; }
}
