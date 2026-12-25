using Merchello.Core.Accounting.Models;
using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.Order;

/// <summary>
/// Published after an order's custom sub-status has changed successfully.
/// </summary>
public class OrderCustomStatusChangedNotification(
    Accounting.Models.Order order,
    CustomOrderStatus? previousStatus,
    CustomOrderStatus? newStatus,
    string? reason = null) : MerchelloNotification
{
    public Accounting.Models.Order Order { get; } = order;

    public CustomOrderStatus? PreviousStatus { get; } = previousStatus;

    public CustomOrderStatus? NewStatus { get; } = newStatus;

    public string? Reason { get; } = reason;

    /// <summary>
    /// Why, for the timeline only. It is internal, so that emails, webhooks and automations cannot send it on.
    /// </summary>
    internal string? StaffReason { get; init; }
}
