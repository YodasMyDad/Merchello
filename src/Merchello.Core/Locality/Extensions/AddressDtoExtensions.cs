using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;

namespace Merchello.Core.Locality.Extensions;

public static class AddressDtoExtensions
{
    public static Address ToAddress(this AddressDto? dto) =>
        new()
        {
            Name = dto?.Name,
            Company = dto?.Company,
            AddressOne = dto?.AddressOne,
            AddressTwo = dto?.AddressTwo,
            TownCity = dto?.TownCity,
            CountyState = new CountyState
            {
                Name = dto?.CountyState,
                RegionCode = dto?.RegionCode
            },
            PostalCode = dto?.PostalCode,
            Country = dto?.Country,
            CountryCode = dto?.CountryCode,
            Email = dto?.Email,
            Phone = dto?.Phone
        };
}
