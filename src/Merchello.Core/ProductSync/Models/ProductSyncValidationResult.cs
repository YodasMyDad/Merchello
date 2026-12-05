namespace Merchello.Core.ProductSync.Models;

public class ProductSyncValidationResult
{
    public bool IsValid => TotalErrorCount == 0;
    public int RowCount { get; set; }
    public int DistinctHandleCount { get; set; }
    public int TotalWarningCount { get; set; }
    public int TotalErrorCount { get; set; }
    public List<ProductSyncIssue> Issues { get; set; } = [];
}
