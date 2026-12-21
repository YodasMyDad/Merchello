using Merchello.Core.Notifications.Base;
using ReturnEntity = Merchello.Core.Returns.Models.Return;

namespace Merchello.Core.Notifications.Return;

/// <summary>
/// Published before a return request (RMA) is rejected. Handlers can cancel rejection.
/// </summary>
public class ReturnRejectingNotification(ReturnEntity returnEntity, string rejectionReason)
    : MerchelloCancelableNotification<ReturnEntity>(returnEntity)
{
    public ReturnEntity Return => Entity;

    public string RejectionReason { get; } = rejectionReason;
}
