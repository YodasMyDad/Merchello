using Merchello.Core.Customers.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Customers.Factories;

public class CustomerAddressFactory
{
    public CustomerAddress Create(
        Guid customerId,
        string? label,
        AddressType addressType,
        bool isDefault,
        string? name,
        string? company,
        string? addressOne,
        string? addressTwo,
        string? townCity,
        string? countyState,
        string? countyStateCode,
        string? postalCode,
        string? country,
        string? countryCode,
        string? phone)
    {
        var now = DateTime.UtcNow;
        return new CustomerAddress
        {
            Id = GuidExtensions.NewSequentialGuid,
            CustomerId = customerId,
            Label = label,
            AddressType = addressType,
            IsDefault = isDefault,
            Name = name,
            Company = company,
            AddressOne = addressOne,
            AddressTwo = addressTwo,
            TownCity = townCity,
            CountyState = countyState,
            CountyStateCode = countyStateCode,
            PostalCode = postalCode,
            Country = country,
            CountryCode = countryCode,
            Phone = phone,
            DateCreated = now,
            DateUpdated = now
        };
    }
}
