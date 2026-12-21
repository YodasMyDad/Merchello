namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Aggregated filter assignment state across all variants of a product root.
/// </summary>
public class ProductRootFiltersSummaryDto
{
    public Guid ProductRootId { get; set; }

    public int TotalVariantCount { get; set; }

    public List<ProductRootFilterAssignmentDto> FilterAssignments { get; set; } = [];
}
