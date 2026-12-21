namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Request payload for exporting selected or filtered customers to CSV.
/// </summary>
public class ExportCustomersRequestDto
{
    public List<Guid>? CustomerIds { get; set; }
    public string? Search { get; set; }
    public bool IncludeAnonymized { get; set; }
    public string? MarketingStatus { get; set; }
    public string? Tag { get; set; }
    public bool? IsFlagged { get; set; }
    public bool? TaxExempt { get; set; }
    public bool? HasAccountTerms { get; set; }
    public bool? HasMemberAccount { get; set; }
    public string? CountryCode { get; set; }
    public Guid? SegmentId { get; set; }
    public string? SortBy { get; set; }
    public string? SortDir { get; set; }
}
