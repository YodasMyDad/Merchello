using Merchello.Core.Notifications.Base;
using ReturnEntity = Merchello.Core.Returns.Models.Return;

namespace Merchello.Core.Notifications.Return;

/// <summary>
/// Published before a return request (RMA) is persisted. Handlers can cancel or modify the return.
/// </summary>
public class ReturnRequestingNotification(ReturnEntity returnEntity)
    : MerchelloCancelableNotification<ReturnEntity>(returnEntity)
{
    public ReturnEntity Return => Entity;
}
