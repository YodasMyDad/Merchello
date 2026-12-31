using Merchello.Core.Checkout.Services;
using Merchello.Core.Locality.Models;

namespace Merchello.Core.Checkout.Models;

/// <summary>
/// Something a buyer must enter before an order can be placed. The checkout page and the agent checkout both ask
/// <see cref="FindMissing"/>, so that they have the same rules.
/// </summary>
/// <param name="Field">The field that is empty.</param>
/// <param name="IsShipping">True for the delivery address; false for the billing address.</param>
public sealed record CheckoutRequiredField(CheckoutAddressField Field, bool IsShipping)
{
    /// <summary>What to tell the buyer.</summary>
    public string Message => (Field, IsShipping) switch
    {
        (CheckoutAddressField.Email, _) => "Email is required.",
        (CheckoutAddressField.Phone, _) => "Phone number is required.",
        (CheckoutAddressField.Company, false) => "Company name is required.",
        (CheckoutAddressField.Company, true) => "Shipping company name is required.",
        (CheckoutAddressField.Name, false) => "Billing name is required.",
        (CheckoutAddressField.Name, true) => "Shipping name is required.",
        (CheckoutAddressField.Address, false) => "Billing address is required.",
        (CheckoutAddressField.Address, true) => "Shipping address is required.",
        (CheckoutAddressField.City, false) => "Billing city is required.",
        (CheckoutAddressField.City, true) => "Shipping city is required.",
        (CheckoutAddressField.Country, false) => "Billing country is required.",
        (CheckoutAddressField.Country, true) => "Shipping country is required.",
        (_, false) => "Billing postal code is required.",
        _ => "Shipping postal code is required."
    };

    /// <summary>
    /// What is still missing, in the order to report it.
    /// </summary>
    /// <param name="billing">The billing address.</param>
    /// <param name="shipping">The delivery address, or null when it is the billing address or there is no delivery.</param>
    /// <param name="settings">The checkout settings of the store.</param>
    public static IEnumerable<CheckoutRequiredField> FindMissing(Address billing, Address? shipping, CheckoutSettings? settings)
    {
        var needsCompany = settings?.CompanyFieldMode == CheckoutFieldRequirement.Required;

        if (string.IsNullOrWhiteSpace(billing.Email))
        {
            yield return new CheckoutRequiredField(CheckoutAddressField.Email, IsShipping: false);
        }

        foreach (var field in FindMissing(billing, needsCompany, settings?.BillingPhoneRequired == true))
        {
            yield return new CheckoutRequiredField(field, IsShipping: false);
        }

        if (shipping == null)
        {
            yield break;
        }

        foreach (var field in FindMissing(shipping, needsCompany, needsPhone: false))
        {
            yield return new CheckoutRequiredField(field, IsShipping: true);
        }
    }

    private static IEnumerable<CheckoutAddressField> FindMissing(Address address, bool needsCompany, bool needsPhone)
    {
        if (string.IsNullOrWhiteSpace(address.Name))
        {
            yield return CheckoutAddressField.Name;
        }

        if (needsCompany && string.IsNullOrWhiteSpace(address.Company))
        {
            yield return CheckoutAddressField.Company;
        }

        if (needsPhone && string.IsNullOrWhiteSpace(address.Phone))
        {
            yield return CheckoutAddressField.Phone;
        }

        if (string.IsNullOrWhiteSpace(address.AddressOne))
        {
            yield return CheckoutAddressField.Address;
        }

        if (string.IsNullOrWhiteSpace(address.TownCity))
        {
            yield return CheckoutAddressField.City;
        }

        if (string.IsNullOrWhiteSpace(address.CountryCode))
        {
            yield return CheckoutAddressField.Country;
        }
        else if (string.IsNullOrWhiteSpace(address.PostalCode) &&
                 !CheckoutValidator.PostalCodeOptionalCountries.Contains(address.CountryCode))
        {
            yield return CheckoutAddressField.PostalCode;
        }
    }
}
