using Merchello.Core.Notifications.Base;
using Merchello.Core.Returns.Models;
using ReturnEntity = Merchello.Core.Returns.Models.Return;

namespace Merchello.Core.Notifications.Return;

/// <summary>
/// Published after a return's status has transitioned.
/// </summary>
public class ReturnStatusChangedNotification(
    ReturnEntity returnEntity,
    ReturnStatus oldStatus,
    ReturnStatus newStatus,
    string? reason = null) : MerchelloNotification
{
    public ReturnEntity Return { get; } = returnEntity;

    public ReturnStatus OldStatus { get; } = oldStatus;

    public ReturnStatus NewStatus { get; } = newStatus;

    public string? Reason { get; } = reason;
}
