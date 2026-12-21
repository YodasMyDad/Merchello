namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Live preview result for unsaved automated segment criteria, including statistics and clickable customer rows.
/// </summary>
public class SegmentCriteriaPreviewResponseDto
{
    public List<CustomerPreviewDto> Items { get; set; } = [];
    public SegmentStatisticsDto Statistics { get; set; } = new();
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalItems { get; set; }
    public int TotalPages { get; set; }
    public bool IsValid { get; set; } = true;
    public List<string> Errors { get; set; } = [];
}
