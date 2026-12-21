namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Request DTO for sending single or bulk customer account activation invites from Backoffice.
/// </summary>
public class SendAccountActivationInvitesDto
{
    /// <summary>
    /// Optional explicit customer IDs (up to 200). When omitted, targets SegmentId or all eligible unlinked customers.
    /// </summary>
    public List<Guid>? CustomerIds { get; set; }

    /// <summary>
    /// Optional customer segment ID (Manual or Automated).
    /// </summary>
    public Guid? SegmentId { get; set; }

    /// <summary>
    /// When true, skips customers who already have an unexpired invite. Default true.
    /// </summary>
    public bool OnlyUninvited { get; set; } = true;

    /// <summary>
    /// Link expiry in days (1–30, default 7).
    /// </summary>
    public int? ExpiryDays { get; set; }
}
