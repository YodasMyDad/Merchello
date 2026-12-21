using Merchello.Core.Notifications.Base;
using ReturnEntity = Merchello.Core.Returns.Models.Return;

namespace Merchello.Core.Notifications.Return;

/// <summary>
/// Published after a return request (RMA) has been rejected.
/// </summary>
public class ReturnRejectedNotification(ReturnEntity returnEntity, string rejectionReason) : MerchelloNotification
{
    public ReturnEntity Return { get; } = returnEntity;

    public string RejectionReason { get; } = rejectionReason;
}
