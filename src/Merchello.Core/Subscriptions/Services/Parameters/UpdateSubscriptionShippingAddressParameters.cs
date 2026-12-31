using Merchello.Core.Locality.Models;

namespace Merchello.Core.Subscriptions.Services.Parameters;

/// <summary>
/// A new delivery address for a subscription's renewals.
/// </summary>
public class UpdateSubscriptionShippingAddressParameters
{
    public required Guid SubscriptionId { get; init; }

    public required Address ShippingAddress { get; init; }

    /// <summary>
    /// The new total of each renewal that was shown and agreed to. Needed when delivery to the new address costs more.
    /// </summary>
    public decimal? ConfirmedRenewalTotal { get; init; }
}
