using Merchello.Core.Protocols.Models;

namespace Merchello.Core.Protocols.Services;

internal static class ProtocolSessionExtensions
{
    /// <summary>
    /// Call this before saving a session that was only read. If somebody was paying at that moment, the payment may have
    /// ended since, and saving the status again would close the checkout for good. The store keeps a claim that is still held.
    /// </summary>
    public static ProtocolSession WithoutClaim(this ProtocolSession session)
    {
        if (session.Status is ProtocolSessionStatuses.CompleteInProgress or ProtocolSessionStatuses.BuyerIsPaying)
        {
            session.Status = ProtocolSessionStatuses.ReadyForComplete;
        }

        return session;
    }
}
