namespace Merchello.Core.Payments.Providers.Interfaces;

/// <summary>
/// For a gateway that gives the capture or cancellation of an authorization its own transaction ID, and can report it
/// without naming the authorization (Buckaroo). Implement it next to <see cref="IPaymentProvider"/>.
/// </summary>
public interface IPaymentRelationProvider
{
    /// <summary>
    /// Whether a transaction is a successful capture or cancellation of this authorization. Throw when the gateway gives no clear
    /// answer: the event is then sent again.
    /// </summary>
    Task<bool> IsMadeFromAsync(string transactionId, string authorizationId, CancellationToken cancellationToken = default);
}
