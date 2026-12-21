namespace Merchello.Core.Customers.Services.Parameters;

/// <summary>
/// Parameters for sending signed single-use account activation invites to migrated/unlinked customers.
/// </summary>
public class SendAccountActivationInvitesParameters
{
    /// <summary>
    /// Optional explicit customer IDs to invite (up to 200 per request).
    /// When empty/null, targets either <see cref="SegmentId"/> or all eligible unlinked customers in store scope.
    /// </summary>
    public List<Guid>? CustomerIds { get; set; }

    /// <summary>
    /// Optional customer segment ID to invite (Manual or Automated). Ignored when <see cref="CustomerIds"/> is provided.
    /// </summary>
    public Guid? SegmentId { get; set; }

    /// <summary>
    /// When true, skips customers who already have an unexpired activation invite sent.
    /// Defaults to true for bulk waves; set false to resend/supersede invites.
    /// </summary>
    public bool OnlyUninvited { get; set; } = true;

    /// <summary>
    /// Optional link lifetime in days (clamped to 1..30, default 7).
    /// </summary>
    public int ExpiryDays { get; set; } = 7;

    /// <summary>
    /// Optional maximum number of invites to send in one batch wave (clamped to 1..500, default 500).
    /// </summary>
    public int MaxBatchSize { get; set; } = 500;

    /// <summary>
    /// Optional backoffice operator user key for audit trail attribution.
    /// </summary>
    public Guid? ActorUserId { get; set; }

    /// <summary>
    /// Optional backoffice operator name for audit trail attribution.
    /// </summary>
    public string? ActorUserName { get; set; }
}
