using Merchello.Core.Checkout.Models;
using Merchello.Core.Locality.Models;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Tells whose details a guest's checkout has. On a shared computer somebody can fill in their own email address while the
/// form still has the address of whoever was there before, and the page saves the two together. So the session keeps the
/// email address that the details came with. Whoever changes an address gives it a new one.
/// </summary>
internal static class DetailsOwner
{
    /// <param name="session">The session of the browser, with the email address it kept before.</param>
    /// <param name="before">The addresses that the basket had.</param>
    /// <param name="after">The addresses that it gets.</param>
    /// <returns>That email address, or an empty text when the addresses say it themselves.</returns>
    public static string FindEmail(CheckoutSession? session, (Address Billing, Address Delivery) before, (Address Billing, Address Delivery) after)
    {
        var isAddressChanged = new[] { after.Billing, after.Delivery }.Any(address =>
            BillingAddressBox.HasAddress(address) && !IsSame(address, before.Billing) && !IsSame(address, before.Delivery));
        if (isAddressChanged)
        {
            return new[] { after.Billing.Email, after.Delivery.Email }.FirstOrDefault(email => !string.IsNullOrWhiteSpace(email)) ?? string.Empty;
        }

        return session?.DetailsEmail ??
               new[] { before.Delivery.Email, before.Billing.Email }.FirstOrDefault(email =>
                   !string.IsNullOrWhiteSpace(email) &&
                   !IsSame(email, after.Billing.Email) &&
                   !IsSame(email, after.Delivery.Email)) ??
               string.Empty;
    }

    /// <summary>
    /// The same for a page that saves the email address alone. An order without delivery has it in the billing address only,
    /// so this is the last moment to see which one the details came with.
    /// </summary>
    public static string FindEmail(CheckoutSession? session, Basket basket, string newEmail)
    {
        var isPickup = BasketPickup.GetLocation(basket) != null;
        var after = Read(basket, isPickup);
        after.Billing.Email = newEmail;
        return FindEmail(session, Read(basket, isPickup), after);
    }

    /// <summary>The addresses that the shopper typed. The one to collect an order from has only their email address.</summary>
    public static (Address Billing, Address Delivery) Read(Basket basket, bool isPickup)
    {
        var delivery = isPickup ? CreateDestinationOnly(basket.ShippingAddress) : BillingAddressBox.Copy(basket.ShippingAddress);
        delivery.Email = basket.ShippingAddress?.Email;
        return (BillingAddressBox.Copy(basket.BillingAddress), delivery);
    }

    /// <summary>What is left of an address when nobody may see whose it was.</summary>
    public static Address CreateDestinationOnly(Address? address)
    {
        var destination = BillingAddressBox.Copy(address);
        destination.Name = string.Empty;
        destination.Company = null;
        destination.AddressOne = string.Empty;
        destination.AddressTwo = null;
        destination.TownCity = string.Empty;
        destination.PostalCode = string.Empty;
        destination.Phone = null;
        destination.Email = null;
        return destination;
    }

    /// <summary>The delivery address that comes back when a shopper who chose pickup chooses delivery again.</summary>
    public static bool IsStashOfSomebodyElse(CheckoutSession session, string? ownEmail) =>
        !string.IsNullOrWhiteSpace(session.StashedShippingAddress?.Email) && !IsSameEmail(session.StashedShippingAddress.Email, ownEmail);

    public static bool IsSameEmail(string? left, string? right) => IsSame(left, right);

    /// <summary>The page can change the country, region and postcode on its own, for a price.</summary>
    private static bool IsSame(Address left, Address right) =>
        IsSame(left.Name, right.Name) &&
        IsSame(left.Company, right.Company) &&
        IsSame(left.AddressOne, right.AddressOne) &&
        IsSame(left.AddressTwo, right.AddressTwo) &&
        IsSame(left.TownCity, right.TownCity) &&
        IsSame(left.Phone, right.Phone);

    private static bool IsSame(string? left, string? right) =>
        string.Equals(left?.Trim() ?? string.Empty, right?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
}
