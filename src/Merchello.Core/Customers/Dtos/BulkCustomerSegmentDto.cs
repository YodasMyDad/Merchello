namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Request payload for bulk adding or removing customers from a manual segment.
/// </summary>
public class BulkCustomerSegmentDto
{
    public List<Guid> CustomerIds { get; set; } = [];
    public Guid SegmentId { get; set; }
    public string Action { get; set; } = "add";
    public string? Notes { get; set; }
}
