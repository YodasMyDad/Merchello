using Merchello.Core.Notifications.Base;
using ReturnEntity = Merchello.Core.Returns.Models.Return;

namespace Merchello.Core.Notifications.Return;

/// <summary>
/// Published after a return request (RMA) is created.
/// </summary>
public class ReturnRequestedNotification(ReturnEntity returnEntity, bool isAutoApproved = false) : MerchelloNotification
{
    public ReturnEntity Return { get; } = returnEntity;

    /// <summary>
    /// True when the return was auto-approved during creation (used by email handlers to suppress duplicate "Requested" + "Approved" emails).
    /// </summary>
    public bool IsAutoApproved { get; } = isAutoApproved;
}
