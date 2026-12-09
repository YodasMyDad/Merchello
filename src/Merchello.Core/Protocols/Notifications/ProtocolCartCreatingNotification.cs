using Merchello.Core.Notifications.Base;
using Merchello.Core.Protocols.Authentication;

namespace Merchello.Core.Protocols.Notifications;

/// <summary>
/// Notification fired before a protocol cart session is created.
/// Handlers can cancel to reject the cart creation.
/// </summary>
public class ProtocolCartCreatingNotification : MerchelloCancelableNotification<object>
{
    public ProtocolCartCreatingNotification(
        object request,
        string protocol,
        AgentIdentity? agent)
        : base(request)
    {
        Protocol = protocol;
        Agent = agent;
    }

    /// <summary>
    /// The incoming cart creation request payload.
    /// </summary>
    public object Request => Entity;

    /// <summary>
    /// The protocol being used (e.g., "ucp").
    /// </summary>
    public string Protocol { get; }

    /// <summary>
    /// The authenticated agent, if any.
    /// </summary>
    public AgentIdentity? Agent { get; }
}
