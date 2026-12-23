using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Services.Parameters;

/// <summary>
/// Parameters for updating an order's status.
/// </summary>
public class UpdateOrderStatusParameters
{
    /// <summary>
    /// The order ID to update.
    /// </summary>
    public required Guid OrderId { get; set; }

    /// <summary>
    /// The new status to set.
    /// </summary>
    public required OrderStatus NewStatus { get; set; }

    /// <summary>
    /// Optional reason for the status change.
    /// </summary>
    public string? Reason { get; set; }

    /// <summary>
    /// Optional expected current status guard. When set, the transition fails cleanly if the order's
    /// current status no longer matches (e.g., concurrent cancellation or promotion).
    /// </summary>
    public OrderStatus? ExpectedCurrentStatus { get; set; }

    /// <summary>
    /// Who is asking. It becomes the owner of a hold placed here, and anyone but staff may only end a hold they own.
    /// Everything outside the post-purchase window counts as staff.
    /// </summary>
    internal OrderHoldOwner RequestedBy { get; init; } = OrderHoldOwner.Staff;
}
