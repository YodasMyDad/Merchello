namespace Merchello.Core.Fulfilment.Services.Parameters;

/// <summary>
/// Parameters for sending one order to its fulfilment provider.
/// </summary>
public class SendOrderToProviderParameters
{
    public required Guid OrderId { get; init; }

    /// <summary>
    /// Set only after a person checked with the provider that it does not have the order. Without it, an order that may
    /// already be there is refused.
    /// </summary>
    public bool IsConfirmedNotReceived { get; init; }
}
