using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Locality.Models;

namespace Merchello.Core.DraftOrders.Helpers;

/// <summary>
/// What the buyer of a quote enters in checkout: the addresses and the payment method. The draft order fills in the
/// addresses once. From then on they are the buyer's, and opening the payment link again only replaces an address that
/// staff changed since.
/// </summary>
internal static class QuoteBuyer
{
    // The names BasketCalculationService remembers the payment method of the basket under
    private const string ProviderKey = "SelectedPaymentProviderAlias";
    private const string MethodKey = "SelectedPaymentMethodAlias";

    /// <summary>The address staff want the order delivered to.</summary>
    public static Address GetDelivery(DraftOrder draft) =>
        draft.ShippingSameAsBilling ? draft.BillingAddress : draft.ShippingAddress;

    /// <summary>
    /// The addresses to go on with when the buyer opens the payment link again.
    /// </summary>
    /// <param name="draft">The draft order as it is now.</param>
    /// <param name="basket">The basket the link made before. It can be gone when this browser entered an address.</param>
    /// <param name="session">What this browser entered, which can be nothing.</param>
    public static (Address Billing, Address Delivery, bool IsSameAsBilling) Choose(
        DraftOrder draft,
        Basket? basket,
        CheckoutSession session)
    {
        var isEntered = basket == null || IsIn(session);
        var billing = isEntered ? session.BillingAddress : basket!.BillingAddress;
        var delivery = isEntered ? session.ShippingAddress : basket!.ShippingAddress;
        var draftDelivery = GetDelivery(draft);
        var quote = QuotedBasket.GetTerms(basket);
        var isBillingChanged = IsChanged(quote?.BillingAddressFingerprint, draft.BillingAddress);
        var isDeliveryChanged = IsChanged(quote?.DeliveryAddressFingerprint, draftDelivery);
        billing = isBillingChanged ? WithContactOf(draft.BillingAddress, billing) : Copy(billing);
        delivery = isDeliveryChanged ? WithContactOf(draftDelivery, delivery) : Copy(delivery);
        var isSameAsBilling = isEntered && !isBillingChanged && !isDeliveryChanged
            ? session.ShippingSameAsBilling
            : AreSame(billing, delivery);
        return (billing, delivery, isSameAsBilling);
    }

    /// <summary>
    /// Gives the basket of a quote what this browser entered. Two browsers can have the same quote open, and the basket
    /// keeps only what the last one saved. Does nothing to a basket that is not a quote.
    /// </summary>
    /// <returns>Whether the basket has to be calculated again for it.</returns>
    public static bool UseIn(Basket basket, CheckoutSession? session)
    {
        if (session == null || !QuotedBasket.IsQuote(basket))
        {
            return false;
        }

        if (IsIn(session))
        {
            basket.BillingAddress = Copy(session.BillingAddress);
            basket.ShippingAddress = Copy(session.ShippingAddress);
        }

        var data = basket.GetProtectedExtendedData();
        var isOtherMethod = Use(ProviderKey, session.SelectedPaymentProviderAlias) | Use(MethodKey, session.SelectedPaymentMethodAlias);
        if (isOtherMethod)
        {
            basket.SetProtectedExtendedData(data);
        }

        return QuotedBasket.GetTerms(basket) is { } quote &&
               (isOtherMethod || !QuoteTax.IsCalculatedFor(quote, basket.ShippingAddress));

        bool Use(string key, string? alias)
        {
            if (Normalize(data.GetValueOrDefault(key)).Equals(Normalize(alias), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            data.Remove(key);
            if (!string.IsNullOrWhiteSpace(alias))
            {
                data[key] = alias.Trim();
            }

            return true;
        }
    }

    /// <summary>Whether this browser has an address in its session.</summary>
    public static bool IsIn(CheckoutSession? session) =>
        session != null && (HasContent(session.BillingAddress) || HasContent(session.ShippingAddress));

    public static bool HasContent(Address? address) =>
        address != null && Values(address).Any(value => !string.IsNullOrWhiteSpace(value));

    public static bool AreSame(Address left, Address right) =>
        Values(left).Select(Normalize).SequenceEqual(Values(right).Select(Normalize), StringComparer.OrdinalIgnoreCase);

    /// <summary>Tells whether staff changed an address, without a second copy of it in the basket.</summary>
    public static string GetFingerprint(Address address) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', Values(address).Select(Normalize)))))[..32];

    public static Address Copy(Address? address) => address == null
        ? new Address()
        : new Address
        {
            Name = address.Name,
            Company = address.Company,
            AddressOne = address.AddressOne,
            AddressTwo = address.AddressTwo,
            TownCity = address.TownCity,
            CountyState = new CountyState { Name = address.CountyState?.Name, RegionCode = address.CountyState?.RegionCode },
            PostalCode = address.PostalCode,
            Country = address.Country,
            CountryCode = address.CountryCode,
            Email = address.Email,
            Phone = address.Phone
        };

    private static bool IsChanged(string? fingerprint, Address address) =>
        fingerprint != null && fingerprint != GetFingerprint(address);

    private static Address WithContactOf(Address address, Address buyer)
    {
        var copy = Copy(address);
        copy.Name = string.IsNullOrWhiteSpace(copy.Name) ? buyer.Name : copy.Name;
        copy.Email = string.IsNullOrWhiteSpace(copy.Email) ? buyer.Email : copy.Email;
        copy.Phone = string.IsNullOrWhiteSpace(copy.Phone) ? buyer.Phone : copy.Phone;
        return copy;
    }

    private static string Normalize(string? value) => value?.Trim() ?? string.Empty;

    private static string?[] Values(Address address) =>
    [
        address.Name, address.Company, address.AddressOne, address.AddressTwo, address.TownCity, address.CountyState?.Name,
        address.CountyState?.RegionCode, address.PostalCode, address.CountryCode, address.Email, address.Phone
    ];
}
