namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Customer segment membership record in a DSAR export (omits internal staff notes and user IDs).
/// </summary>
public class DsarSegmentMembershipDto
{
    public Guid SegmentId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string SegmentType { get; set; } = string.Empty;

    public DateTime? DateAddedUtc { get; set; }
}
