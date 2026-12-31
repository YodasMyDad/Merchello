using Merchello.Core.Locality.Dtos;

namespace Merchello.Core.Subscriptions.Dtos;

public class UpdateSubscriptionShippingAddressDto
{
    public AddressDto ShippingAddress { get; set; } = new();

    /// <summary>
    /// The new total of each renewal that the customer agreed to, from the 409 answer to the first request.
    /// </summary>
    public decimal? ConfirmedRenewalTotal { get; set; }
}
