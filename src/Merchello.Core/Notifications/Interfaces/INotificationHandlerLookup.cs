using Umbraco.Cms.Core.Notifications;

namespace Merchello.Core.Notifications.Interfaces;

/// <summary>
/// Tells whether a site handles a notification at all. Work that only a handler needs can then be left out.
/// </summary>
internal interface INotificationHandlerLookup
{
    bool HasHandlers<TNotification>()
        where TNotification : INotification;
}
