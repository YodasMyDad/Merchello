namespace Merchello.Core.Customers.Services.Parameters;

/// <summary>
/// Parameters for bulk adding or removing customers from a manual customer segment.
/// </summary>
public class BulkUpdateCustomerSegmentsParameters
{
    public List<Guid> CustomerIds { get; init; } = [];
    public Guid SegmentId { get; init; }
    public bool Remove { get; init; }
    public string? Notes { get; init; }
    public Guid? ActorUserId { get; init; }
}
