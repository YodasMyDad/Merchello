namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Delta request for batch-applying or removing filters across variants of a product root
/// without clobbering untouched per-variant filter assignments.
/// </summary>
public class BatchUpdateProductRootFiltersDto
{
    public List<Guid> AddFilterIds { get; set; } = [];

    public List<Guid> RemoveFilterIds { get; set; } = [];

    /// <summary>
    /// Optional subset of variant IDs to update. When null or empty, applies to all variants of the product root.
    /// </summary>
    public List<Guid>? VariantIds { get; set; }
}
