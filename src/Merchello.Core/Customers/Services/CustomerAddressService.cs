using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Customers.Services;

public class CustomerAddressService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider) : ICustomerAddressService
{
    public async Task<List<CustomerAddressDto>> GetByCustomerIdAsync(
        Guid customerId,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var addresses = await scope.ExecuteWithContextAsync(async db =>
            await db.CustomerAddresses
                .AsNoTracking()
                .Where(a => a.CustomerId == customerId)
                .OrderByDescending(a => a.IsDefault)
                .ThenByDescending(a => a.DateCreated)
                .ToListAsync(cancellationToken));
        scope.Complete();

        return addresses.Select(a => new CustomerAddressDto
        {
            Id = a.Id,
            CustomerId = a.CustomerId,
            Label = a.Label,
            AddressType = a.AddressType,
            IsDefault = a.IsDefault,
            Name = a.Name,
            Company = a.Company,
            AddressOne = a.AddressOne,
            AddressTwo = a.AddressTwo,
            TownCity = a.TownCity,
            CountyState = a.CountyState,
            RegionCode = a.CountyStateCode,
            PostalCode = a.PostalCode,
            Country = a.Country,
            CountryCode = a.CountryCode,
            Phone = a.Phone,
            DateCreated = a.DateCreated
        }).ToList();
    }
}
