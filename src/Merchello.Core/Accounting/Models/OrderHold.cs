namespace Merchello.Core.Accounting.Models;

/// <summary>
/// The hold an order is on, with what staff need to know before they release it.
/// </summary>
public record OrderHold
{
    /// <summary>
    /// The order on hold.
    /// </summary>
    public required Guid OrderId { get; init; }

    /// <summary>
    /// Identifies this hold. A hold placed again has another version, so an old page cannot release it.
    /// </summary>
    public required string Version { get; init; }

    /// <summary>
    /// What put the order on hold.
    /// </summary>
    public required OrderHoldSource Source { get; init; }

    /// <summary>
    /// The member of staff who placed the hold, when known.
    /// </summary>
    public string? PlacedByName { get; init; }

    /// <summary>
    /// When the hold was placed (UTC), when known.
    /// </summary>
    public DateTime? PlacedAtUtc { get; init; }

    /// <summary>
    /// The reason given for the hold, for staff only.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>
    /// The status the order returns to when staff release it now.
    /// </summary>
    public required OrderStatus ReleaseStatus { get; init; }

    /// <summary>
    /// Whether the invoice is fully paid, so that work waiting for the release starts at once.
    /// </summary>
    public required bool IsPaid { get; init; }

    /// <summary>
    /// Whether the order may go to its fulfilment provider without anybody asking for it: it is paid, also when a part of
    /// that was paid back since.
    /// </summary>
    public bool IsSettled { get; init; }

    /// <summary>
    /// What makes releasing the order risky.
    /// </summary>
    public required IReadOnlyList<OrderHoldWarning> Warnings { get; init; }
}
