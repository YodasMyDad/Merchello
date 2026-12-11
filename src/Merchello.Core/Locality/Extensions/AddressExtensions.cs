using Merchello.Core.Locality.Models;

namespace Merchello.Core.Locality.Extensions;

/// <summary>
/// Deep-cloning helpers for owned <see cref="Address"/> instances so two EF Core owned navigations
/// (e.g. <c>BillingAddress</c> and <c>ShippingAddress</c>) never share the same object reference.
/// </summary>
public static class AddressExtensions
{
    public static Address Clone(this Address source)
    {
        ArgumentNullException.ThrowIfNull(source);

        return new Address
        {
            Name = source.Name,
            Company = source.Company,
            AddressOne = source.AddressOne,
            AddressTwo = source.AddressTwo,
            TownCity = source.TownCity,
            CountyState = source.CountyState is null
                ? new CountyState()
                : new CountyState
                {
                    Name = source.CountyState.Name,
                    RegionCode = source.CountyState.RegionCode
                },
            PostalCode = source.PostalCode,
            Country = source.Country,
            CountryCode = source.CountryCode,
            Email = source.Email,
            Phone = source.Phone
        };
    }
}
