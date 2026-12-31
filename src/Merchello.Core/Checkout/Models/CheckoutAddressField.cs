namespace Merchello.Core.Checkout.Models;

/// <summary>
/// A field of a checkout address that can be required, see <see cref="CheckoutRequiredField"/>.
/// </summary>
public enum CheckoutAddressField
{
    Email,
    Name,
    Company,
    Phone,
    Address,
    City,
    Country,
    PostalCode
}
