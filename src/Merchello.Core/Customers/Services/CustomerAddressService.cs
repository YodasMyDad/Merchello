using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Customers.Services;

public class CustomerAddressService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    CustomerAddressFactory? addressFactory = null) : ICustomerAddressService
{
    private readonly CustomerAddressFactory _addressFactory = addressFactory ?? new CustomerAddressFactory();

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

        return addresses.Select(MapToDto).ToList();
    }

    public async Task<CustomerAddressDto?> GetByIdAsync(
        Guid customerId,
        Guid addressId,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var address = await scope.ExecuteWithContextAsync(async db =>
            await db.CustomerAddresses
                .AsNoTracking()
                .FirstOrDefaultAsync(a => a.Id == addressId && a.CustomerId == customerId, cancellationToken));
        scope.Complete();

        return address == null ? null : MapToDto(address);
    }

    public async Task<CrudResult<CustomerAddressDto>> CreateAsync(
        Guid customerId,
        CreateCustomerAddressDto dto,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<CustomerAddressDto>();
        if (string.IsNullOrWhiteSpace(dto.Name) ||
            string.IsNullOrWhiteSpace(dto.AddressOne) ||
            string.IsNullOrWhiteSpace(dto.TownCity) ||
            string.IsNullOrWhiteSpace(dto.PostalCode) ||
            string.IsNullOrWhiteSpace(dto.CountryCode))
        {
            result.AddErrorMessage("Name, street address, city, postal code, and country code are required.");
            return result;
        }

        CustomerAddress? created = null;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var customerExists = await db.Customers.AnyAsync(c => c.Id == customerId && !c.IsAnonymized, cancellationToken);
                if (!customerExists)
                {
                    result.AddErrorMessage("Customer not found.");
                    return false;
                }

                if (dto.IsDefault)
                {
                    await ClearConflictingDefaultsAsync(db, customerId, dto.AddressType, excludeId: null, cancellationToken);
                }

                created = _addressFactory.Create(
                    customerId,
                    dto.Label?.Trim(),
                    dto.AddressType,
                    dto.IsDefault,
                    dto.Name.Trim(),
                    dto.Company?.Trim(),
                    dto.AddressOne.Trim(),
                    dto.AddressTwo?.Trim(),
                    dto.TownCity.Trim(),
                    dto.CountyState?.Trim(),
                    dto.RegionCode?.Trim().ToUpperInvariant(),
                    dto.PostalCode.Trim(),
                    string.IsNullOrWhiteSpace(dto.Country) ? dto.CountryCode.Trim().ToUpperInvariant() : dto.Country.Trim(),
                    dto.CountryCode.Trim().ToUpperInvariant(),
                    dto.Phone?.Trim());

                db.CustomerAddresses.Add(created);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });

            if (ok)
            {
                scope.Complete();
            }
        }

        if (created != null)
        {
            result.ResultObject = MapToDto(created);
        }

        return result;
    }

    public async Task<CrudResult<CustomerAddressDto>> UpdateAsync(
        Guid customerId,
        Guid addressId,
        UpdateCustomerAddressDto dto,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<CustomerAddressDto>();
        CustomerAddress? updated = null;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var existing = await db.CustomerAddresses
                    .FirstOrDefaultAsync(a => a.Id == addressId && a.CustomerId == customerId, cancellationToken);
                if (existing == null)
                {
                    result.AddErrorMessage("Address not found.");
                    return false;
                }

                var nextType = dto.AddressType ?? existing.AddressType;
                var nextDefault = dto.IsDefault ?? existing.IsDefault;

                if (nextDefault)
                {
                    await ClearConflictingDefaultsAsync(db, customerId, nextType, excludeId: existing.Id, cancellationToken);
                }

                if (dto.Label != null) existing.Label = dto.Label.Trim();
                existing.AddressType = nextType;
                existing.IsDefault = nextDefault;
                if (dto.Name != null) existing.Name = dto.Name.Trim();
                if (dto.Company != null) existing.Company = dto.Company.Trim();
                if (dto.AddressOne != null) existing.AddressOne = dto.AddressOne.Trim();
                if (dto.AddressTwo != null) existing.AddressTwo = dto.AddressTwo.Trim();
                if (dto.TownCity != null) existing.TownCity = dto.TownCity.Trim();
                if (dto.CountyState != null) existing.CountyState = dto.CountyState.Trim();
                if (dto.RegionCode != null) existing.CountyStateCode = dto.RegionCode.Trim().ToUpperInvariant();
                if (dto.PostalCode != null) existing.PostalCode = dto.PostalCode.Trim();
                if (dto.Country != null) existing.Country = dto.Country.Trim();
                if (dto.CountryCode != null) existing.CountryCode = dto.CountryCode.Trim().ToUpperInvariant();
                if (dto.Phone != null) existing.Phone = dto.Phone.Trim();
                existing.DateUpdated = DateTime.UtcNow;

                await db.SaveChangesAsync(cancellationToken);
                updated = existing;
                return true;
            });

            if (ok)
            {
                scope.Complete();
            }
        }

        if (updated != null)
        {
            result.ResultObject = MapToDto(updated);
        }

        return result;
    }

    public async Task<bool> DeleteAsync(
        Guid customerId,
        Guid addressId,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var deleted = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var existing = await db.CustomerAddresses
                .FirstOrDefaultAsync(a => a.Id == addressId && a.CustomerId == customerId, cancellationToken);
            if (existing == null)
            {
                return false;
            }

            db.CustomerAddresses.Remove(existing);
            await db.SaveChangesAsync(cancellationToken);
            return true;
        });

        if (deleted)
        {
            scope.Complete();
        }

        return deleted;
    }

    public async Task<CrudResult<CustomerAddressDto>> SetDefaultAsync(
        Guid customerId,
        Guid addressId,
        CancellationToken cancellationToken = default) =>
        await UpdateAsync(customerId, addressId, new UpdateCustomerAddressDto { IsDefault = true }, cancellationToken);

    private static async Task ClearConflictingDefaultsAsync(
        MerchelloDbContext db,
        Guid customerId,
        AddressType addressType,
        Guid? excludeId,
        CancellationToken ct)
    {
        var siblings = await db.CustomerAddresses
            .Where(a => a.CustomerId == customerId && a.IsDefault && (excludeId == null || a.Id != excludeId.Value))
            .ToListAsync(ct);

        foreach (var sibling in siblings)
        {
            var overlaps = addressType == AddressType.Both ||
                           sibling.AddressType == AddressType.Both ||
                           sibling.AddressType == addressType;
            if (overlaps)
            {
                sibling.IsDefault = false;
                sibling.DateUpdated = DateTime.UtcNow;
            }
        }
    }

    private static CustomerAddressDto MapToDto(CustomerAddress a) => new()
    {
        Id = a.Id,
        CustomerId = a.CustomerId,
        Label = a.Label,
        AddressType = a.AddressType,
        AddressTypeLabel = a.AddressType.ToString(),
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
        DateCreated = a.DateCreated,
        DateUpdated = a.DateUpdated
    };
}
