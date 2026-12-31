namespace Merchello.Core.Fulfilment.Services.Parameters;

/// <summary>
/// Parameters for retrying a failed fulfilment submission.
/// </summary>
public class RetryFulfilmentOrderParameters
{
    public required Guid OrderId { get; init; }

    /// <summary>
    /// Set only after a person checked with the provider that it does not have the order. Without it, an order that may
    /// already be there is refused.
    /// </summary>
    public bool IsConfirmedNotReceived { get; init; }

    /// <summary>
    /// Set when nobody asked for this retry. An order that was refunded in full is then not sent, and staff see why. They
    /// can still send it themselves.
    /// </summary>
    public bool IsAutomatic { get; init; }
}
