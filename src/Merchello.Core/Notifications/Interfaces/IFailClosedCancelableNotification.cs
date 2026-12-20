using Umbraco.Cms.Core.Notifications;

namespace Merchello.Core.Notifications.Interfaces;

/// <summary>
/// Optional marker contract for cancelable notifications whose validation/security handlers
/// must fail closed (cancelling the operation) when a handler throws an unhandled exception.
/// </summary>
public interface IFailClosedCancelableNotification : ICancelableNotification
{
    /// <summary>
    /// When true, an unhandled exception from any handler cancels the notification instead of failing open.
    /// </summary>
    bool FailClosedOnHandlerError { get; }

    /// <summary>
    /// Cancels the notification with a safe error reason when a handler throws unexpectedly.
    /// </summary>
    void CancelOnHandlerError(string reason);
}
