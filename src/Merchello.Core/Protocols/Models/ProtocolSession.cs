namespace Merchello.Core.Protocols.Models;

/// <summary>
/// Persisted state for stateless commerce protocol sessions (checkout sessions and carts).
/// Provides durable ownership, shipping selections, buyer consent, context, signals, and terminal snapshots
/// without relying on cookie-backed HttpContext.Session.
/// </summary>
public class ProtocolSession
{
    public Guid Id { get; set; }

    /// <summary>
    /// Store ID that owns this protocol session (null for legacy default-store rows).
    /// </summary>
    public Guid? StoreId { get; set; }

    public string Protocol { get; set; } = ProtocolAliases.Ucp;

    /// <summary>
    /// Session resource type: "checkout" or "cart".
    /// </summary>
    public string SessionType { get; set; } = "checkout";

    /// <summary>
    /// Owning agent identifier (e.g. UCP profile URI).
    /// </summary>
    public string AgentId { get; set; } = string.Empty;

    /// <summary>
    /// Agent profile URI, if known.
    /// </summary>
    public string? ProfileUri { get; set; }

    /// <summary>
    /// Protocol session lifecycle status (incomplete, requires_escalation, ready_for_complete, complete_in_progress, completed, canceled, active).
    /// </summary>
    public string Status { get; set; } = ProtocolSessionStatuses.Incomplete;

    /// <summary>
    /// Source cart ID when a checkout session was created from a cart (for idempotent conversion).
    /// </summary>
    public Guid? LinkedCartId { get; set; }

    /// <summary>
    /// Associated Merchello invoice ID once order creation begins or completes.
    /// </summary>
    public Guid? InvoiceId { get; set; }

    /// <summary>
    /// JSON-serialized <see cref="ProtocolSessionStateData"/> payload.
    /// </summary>
    public string StateJson { get; set; } = "{}";

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset ExpiresAtUtc { get; set; } = DateTimeOffset.UtcNow.AddHours(6);

    public string ConcurrencyStamp { get; set; } = Guid.NewGuid().ToString();
}
