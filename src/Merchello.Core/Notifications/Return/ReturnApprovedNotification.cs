using Merchello.Core.Notifications.Base;
using ReturnEntity = Merchello.Core.Returns.Models.Return;

namespace Merchello.Core.Notifications.Return;

/// <summary>
/// Published after a return request (RMA) has been approved.
/// </summary>
public class ReturnApprovedNotification(ReturnEntity returnEntity) : MerchelloNotification
{
    public ReturnEntity Return { get; } = returnEntity;
}
