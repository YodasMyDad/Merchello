using Merchello.Core.Locality.Dtos;

namespace Merchello.Core.Subscriptions.Dtos;

public class UpdateSubscriptionShippingAddressDto
{
    public AddressDto ShippingAddress { get; set; } = new();
}
