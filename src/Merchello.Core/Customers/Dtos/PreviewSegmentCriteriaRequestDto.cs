using Merchello.Core.Customers.Models;

namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Request payload for live pre-save preview of automated segment criteria.
/// </summary>
public class PreviewSegmentCriteriaRequestDto
{
    public List<SegmentCriteriaDto> Criteria { get; set; } = [];
    public SegmentMatchMode MatchMode { get; set; } = SegmentMatchMode.All;
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
}
