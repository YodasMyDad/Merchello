using Merchello.Core.Checkout.Models;
using Merchello.Core.Locality.Models;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// The box "Use shipping address as billing address". The session of one browser remembers it, and ticks it for a shopper
/// who is new there. The addresses are in the basket, which the shopper can fill in with another browser. A box that is
/// ticked while the basket has two different addresses is therefore out of date.
/// </summary>
internal static class BillingAddressBox
{
    public static bool IsTicked(CheckoutSession session, Address? billing, Address? delivery) =>
        session.ShippingSameAsBilling && !IsAnotherAddress(billing, delivery);

    /// <summary>
    /// Uses the delivery address for billing too. The delivery address is the one the shopper sees and fills in, so it is
    /// never the other way round, unless there is only a billing address.
    /// </summary>
    public static void UseDeliveryAddress(Basket basket)
    {
        var (billing, delivery) = (basket.BillingAddress, basket.ShippingAddress);
        if (!HasAddress(delivery) && HasAddress(billing))
        {
            billing.CountryCode = delivery.CountryCode;
            return;
        }

        billing.Name = delivery.Name;
        billing.Company = delivery.Company;
        billing.AddressOne = delivery.AddressOne;
        billing.AddressTwo = delivery.AddressTwo;
        billing.TownCity = delivery.TownCity;
        billing.CountyState = new CountyState { Name = delivery.CountyState?.Name, RegionCode = delivery.CountyState?.RegionCode };
        billing.PostalCode = delivery.PostalCode;
        billing.Country = delivery.Country;
        billing.CountryCode = delivery.CountryCode;
        billing.Phone = string.IsNullOrWhiteSpace(delivery.Phone) ? billing.Phone : delivery.Phone;
    }

    /// <summary>
    /// The storefront can change the country and region of the delivery address alone, so these do not make it another one.
    /// </summary>
    private static bool IsAnotherAddress(Address? billing, Address? delivery) =>
        HasAddress(billing) &&
        HasAddress(delivery) &&
        (!IsSame(billing!.AddressOne, delivery!.AddressOne) ||
         !IsSame(billing.AddressTwo, delivery.AddressTwo) ||
         !IsSame(billing.TownCity, delivery.TownCity) ||
         (IsSame(billing.CountryCode, delivery.CountryCode) && !IsSame(billing.PostalCode, delivery.PostalCode)) ||
         IsOther(billing.Name, delivery.Name) ||
         IsOther(billing.Company, delivery.Company) ||
         IsOther(billing.Phone, delivery.Phone));

    private static bool HasAddress(Address? address) =>
        address != null &&
        new[] { address.Name, address.Company, address.AddressOne, address.AddressTwo, address.TownCity }.Any(x => !string.IsNullOrWhiteSpace(x));

    /// <summary>An agent can leave out who pays, or their phone number. That is not somebody else.</summary>
    private static bool IsOther(string? billing, string? delivery) => !string.IsNullOrWhiteSpace(billing) && !IsSame(billing, delivery);

    private static bool IsSame(string? a, string? b) =>
        string.Equals(a?.Trim() ?? string.Empty, b?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
}
