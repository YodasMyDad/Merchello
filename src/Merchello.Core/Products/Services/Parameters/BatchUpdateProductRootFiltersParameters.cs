namespace Merchello.Core.Products.Services.Parameters;

/// <summary>
/// Parameters for batch-updating filter assignments across variants of a product root.
/// </summary>
public class BatchUpdateProductRootFiltersParameters
{
    public required Guid ProductRootId { get; init; }

    public List<Guid> AddFilterIds { get; init; } = [];

    public List<Guid> RemoveFilterIds { get; init; } = [];

    /// <summary>
    /// Optional subset of variant IDs to update. When null or empty, updates all variants of the product root.
    /// </summary>
    public List<Guid>? VariantIds { get; init; }
}
