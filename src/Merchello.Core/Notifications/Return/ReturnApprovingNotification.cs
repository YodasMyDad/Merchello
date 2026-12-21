using Merchello.Core.Notifications.Base;
using ReturnEntity = Merchello.Core.Returns.Models.Return;

namespace Merchello.Core.Notifications.Return;

/// <summary>
/// Published before a return request (RMA) is approved. Handlers can cancel approval.
/// </summary>
public class ReturnApprovingNotification(ReturnEntity returnEntity)
    : MerchelloCancelableNotification<ReturnEntity>(returnEntity)
{
    public ReturnEntity Return => Entity;
}
