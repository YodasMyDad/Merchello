namespace Merchello.Core.Products.Dtos;

/// <summary>
/// Outcome summary returned by <c>POST /umbraco/api/v1/products/bulk-edit</c>.
/// </summary>
public class BulkEditProductsResultDto
{
    public int ProcessedRootCount { get; set; }
    public int UpdatedVariantCount { get; set; }
    public int SkippedCount { get; set; }

    /// <summary>
    /// Products whose publish or unpublish date had already passed and was removed by the status change.
    /// </summary>
    public int RemovedScheduleDateCount { get; set; }

    public List<string> Errors { get; set; } = [];
}
