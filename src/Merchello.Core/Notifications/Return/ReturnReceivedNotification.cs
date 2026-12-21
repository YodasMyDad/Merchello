using Merchello.Core.Notifications.Base;
using ReturnEntity = Merchello.Core.Returns.Models.Return;

namespace Merchello.Core.Notifications.Return;

/// <summary>
/// Published after returned items are received and graded.
/// </summary>
public class ReturnReceivedNotification(ReturnEntity returnEntity) : MerchelloNotification
{
    public ReturnEntity Return { get; } = returnEntity;
}
