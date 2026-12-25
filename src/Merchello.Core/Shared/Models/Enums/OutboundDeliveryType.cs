namespace Merchello.Core.Shared.Models.Enums;

/// <summary>
/// Type of outbound delivery.
/// </summary>
public enum OutboundDeliveryType
{
    /// <summary>
    /// HTTP webhook delivery.
    /// </summary>
    Webhook = 0,

    /// <summary>
    /// Email delivery.
    /// </summary>
    Email = 1,

    /// <summary>
    /// Signed UCP order event for the agent that placed the order. It has no webhook subscription.
    /// </summary>
    UcpWebhook = 2
}
