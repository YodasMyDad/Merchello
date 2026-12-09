using Merchello.Core.Accounting.Models;
using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.Order;

/// <summary>
/// Published before an order's custom sub-status changes. Handlers can modify or cancel the assignment.
/// </summary>
public class OrderCustomStatusChangingNotification(
    Accounting.Models.Order order,
    CustomOrderStatus? previousStatus,
    CustomOrderStatus? newStatus,
    string? reason = null) : MerchelloCancelableNotification<Accounting.Models.Order>(order)
{
    public Accounting.Models.Order Order => Entity;

    public CustomOrderStatus? PreviousStatus { get; } = previousStatus;

    public CustomOrderStatus? NewStatus { get; } = newStatus;

    public string? Reason { get; } = reason;
}
