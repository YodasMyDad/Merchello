namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Summary returned after refreshing materialized memberships for an automated collection.
/// </summary>
public class SmartCollectionRefreshResultDto
{
    public Guid CollectionId { get; set; }

    public int AddedCount { get; set; }

    public int RemovedCount { get; set; }

    public int TotalProductCount { get; set; }

    public DateTime EvaluatedAtUtc { get; set; }
}
