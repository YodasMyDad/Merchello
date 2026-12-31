using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.DraftOrders.Helpers;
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
    public static void UseDeliveryAddress(Basket basket) => UseDeliveryAddress(basket.BillingAddress, basket.ShippingAddress);

    /// <summary>
    /// Shows the addresses of a basket in a browser that opens it with a link. The box is ticked there, unless the basket has
    /// two different addresses or is collected. In a quote that staff made, a billing address that is not filled in is another
    /// one too.
    /// </summary>
    public static async Task OpenAsync(ICheckoutSessionService sessions, Basket basket, CancellationToken ct)
    {
        var session = await BasketPickup.OpenAsync(sessions, basket, await sessions.GetSessionAsync(basket.Id, ct), ct);
        var (billing, delivery) = (Copy(basket.BillingAddress), Copy(basket.ShippingAddress));
        var isPickup = BasketPickup.IsChosenIn(session);
        var isAnother = QuotedBasket.IsQuote(basket) ? !QuoteBuyer.AreSame(billing, delivery) : IsAnotherAddress(billing, delivery);
        var isTicked = !isPickup && !isAnother;
        if (isTicked)
        {
            UseDeliveryAddress(billing, delivery);
        }

        await sessions.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = basket.Id,
            Billing = billing,
            Shipping = delivery,
            SameAsBilling = isTicked,
            PreservePickupShippingAddress = isPickup,
            PreserveExistingMarketingPreference = true,
            HasExplicitMarketingPreference = false
        }, ct);
    }

    public static Address Copy(Address? address) => QuoteBuyer.Copy(address);

    /// <summary>Whether there is more than the country, region and postcode that an estimate asks for.</summary>
    public static bool HasAddress(Address? address) =>
        address != null &&
        new[] { address.Name, address.Company, address.AddressOne, address.AddressTwo, address.TownCity }.Any(x => !string.IsNullOrWhiteSpace(x));

    private static void UseDeliveryAddress(Address billing, Address delivery)
    {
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
        billing.Email = string.IsNullOrWhiteSpace(billing.Email) ? delivery.Email : billing.Email;
    }

    /// <summary>
    /// The storefront can change the country and region of the delivery address alone, so these do not make it another one.
    /// </summary>
    public static bool IsAnotherAddress(Address? billing, Address? delivery) =>
        HasAddress(billing) &&
        HasAddress(delivery) &&
        (!IsSame(billing!.AddressOne, delivery!.AddressOne) ||
         !IsSame(billing.AddressTwo, delivery.AddressTwo) ||
         !IsSame(billing.TownCity, delivery.TownCity) ||
         (IsSame(billing.CountryCode, delivery.CountryCode) && !IsSame(billing.PostalCode, delivery.PostalCode)) ||
         IsOther(billing.Name, delivery.Name) ||
         IsOther(billing.Company, delivery.Company) ||
         IsOther(billing.Phone, delivery.Phone));

    /// <summary>An agent can leave out who pays, or their phone number. That is not somebody else.</summary>
    private static bool IsOther(string? billing, string? delivery) => !string.IsNullOrWhiteSpace(billing) && !IsSame(billing, delivery);

    private static bool IsSame(string? a, string? b) =>
        string.Equals(a?.Trim() ?? string.Empty, b?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
}
