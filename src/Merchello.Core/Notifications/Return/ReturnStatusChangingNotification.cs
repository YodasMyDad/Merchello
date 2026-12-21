using Merchello.Core.Notifications.Base;
using Merchello.Core.Returns.Models;
using ReturnEntity = Merchello.Core.Returns.Models.Return;

namespace Merchello.Core.Notifications.Return;

/// <summary>
/// Published before a return's status transitions. Handlers can cancel the transition.
/// </summary>
public class ReturnStatusChangingNotification(
    ReturnEntity returnEntity,
    ReturnStatus oldStatus,
    ReturnStatus newStatus,
    string? reason = null) : MerchelloCancelableNotification<ReturnEntity>(returnEntity)
{
    public ReturnEntity Return => Entity;

    public ReturnStatus OldStatus { get; } = oldStatus;

    public ReturnStatus NewStatus { get; } = newStatus;

    public string? Reason { get; } = reason;
}
