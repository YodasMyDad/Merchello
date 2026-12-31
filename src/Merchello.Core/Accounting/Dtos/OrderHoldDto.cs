using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// The hold an order is on, with what staff should know before they release it.
/// </summary>
public class OrderHoldDto
{
    /// <summary>
    /// Identifies this hold. Send it back as <see cref="ReleaseOrderHoldDto.HoldVersion"/>.
    /// </summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>
    /// What put the order on hold, as an <see cref="OrderHoldSource"/> name (e.g., "Dispute").
    /// </summary>
    public string Source { get; set; } = nameof(OrderHoldSource.Unknown);

    /// <summary>
    /// The member of staff who placed the hold, when known.
    /// </summary>
    public string? PlacedByName { get; set; }

    /// <summary>
    /// When the hold was placed (UTC), when known.
    /// </summary>
    public DateTime? PlacedAtUtc { get; set; }

    /// <summary>
    /// The reason given for the hold.
    /// </summary>
    public string? Reason { get; set; }

    /// <summary>
    /// The status the order returns to when it is released.
    /// </summary>
    public OrderStatus ReleaseStatus { get; set; }

    /// <summary>
    /// Human-readable label of <see cref="ReleaseStatus"/>.
    /// </summary>
    public string ReleaseStatusLabel { get; set; } = string.Empty;

    /// <summary>
    /// Whether releasing the order sends it to its fulfilment provider at once.
    /// </summary>
    public bool SubmitsToFulfilmentProvider { get; set; }

    /// <summary>
    /// What makes releasing the order risky, as <see cref="OrderHoldWarning"/> names (e.g., "OpenDispute").
    /// </summary>
    public List<string> Warnings { get; set; } = [];
}
