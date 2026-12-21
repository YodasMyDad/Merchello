namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Aggregate result of a bulk order operation across selected invoices.
/// </summary>
public class BulkOrderActionResultDto
{
    public int RequestedCount { get; set; }
    public int SucceededCount { get; set; }
    public int SkippedCount { get; set; }
    public int FailedCount { get; set; }
    public List<BulkOrderActionItemResultDto> Items { get; set; } = [];
}
