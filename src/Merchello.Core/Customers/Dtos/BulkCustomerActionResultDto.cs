namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Outcome summary for bulk customer operations.
/// </summary>
public class BulkCustomerActionResultDto
{
    public int TotalRequested { get; set; }
    public int SucceededCount { get; set; }
    public int SkippedCount { get; set; }
    public int FailedCount { get; set; }
    public List<string> Errors { get; set; } = [];
}
