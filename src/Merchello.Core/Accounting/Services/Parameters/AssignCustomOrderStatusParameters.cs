using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Services.Parameters;

public class AssignCustomOrderStatusParameters
{
    public required Guid OrderId { get; init; }
    public Guid? CustomOrderStatusId { get; init; }
    public string? CustomOrderStatusAlias { get; init; }

    /// <summary>
    /// Why, for the timeline and the custom status notification. It is not a reason for the order status, which customers
    /// and suppliers can read.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>
    /// Why, for the timeline only. Unlike <see cref="Reason"/> it is not sent to webhooks, emails or automations.
    /// </summary>
    public string? StaffReason { get; init; }

    /// <summary>
    /// Also changes the order status to the one the custom status stands for. An order on hold keeps its hold and only
    /// gets the label, unless the custom status stands for <see cref="OrderStatus.Cancelled"/>.
    /// </summary>
    public bool SyncMappedOrderStatus { get; init; }

    /// <summary>
    /// When set, the order status is only synced while the order still has this status.
    /// </summary>
    public OrderStatus? ExpectedOrderStatus { get; init; }
}
