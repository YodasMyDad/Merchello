using Merchello.Core.Checkout.Services;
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
    private const int MaxLabelLength = 100;
    private const int MaxNameLength = 200;
    private const int MaxCompanyLength = 200;
    private const int MaxAddressLineLength = 500;
    private const int MaxTownCityLength = 200;
    private const int MaxCountyStateLength = 200;
    private const int MaxRegionCodeLength = 20;
    private const int MaxPostalCodeLength = 20;
    private const int MaxCountryLength = 100;
    private const int MaxCountryCodeLength = 10;
    private const int MaxPhoneLength = 50;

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
        var normalizedCountryCode = dto.CountryCode?.Trim().ToUpperInvariant() ?? string.Empty;
        var postalOptional = IsPostalCodeOptional(normalizedCountryCode);

        if (string.IsNullOrWhiteSpace(dto.Name) ||
            string.IsNullOrWhiteSpace(dto.AddressOne) ||
            string.IsNullOrWhiteSpace(dto.TownCity) ||
            string.IsNullOrWhiteSpace(normalizedCountryCode) ||
            (!postalOptional && string.IsNullOrWhiteSpace(dto.PostalCode)))
        {
            result.AddErrorMessage(postalOptional
                ? "Name, street address, city, and country code are required."
                : "Name, street address, city, postal code, and country code are required.");
            return result;
        }

        if (ValidateMaxLengths(
                dto.Label,
                dto.Name,
                dto.Company,
                dto.AddressOne,
                dto.AddressTwo,
                dto.TownCity,
                dto.CountyState,
                dto.RegionCode,
                dto.PostalCode,
                dto.Country,
                dto.CountryCode,
                dto.Phone) is { } lengthError)
        {
            result.AddErrorMessage(lengthError);
            return result;
        }

        CustomerAddress? created = null;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var customer = await db.Customers
                    .AsNoTracking()
                    .Where(c => c.Id == customerId)
                    .Select(c => new { c.IsAnonymized })
                    .FirstOrDefaultAsync(cancellationToken);
                if (customer == null)
                {
                    result.AddErrorMessage("Customer not found.");
                    return false;
                }

                if (customer.IsAnonymized)
                {
                    result.AddErrorMessage("Cannot modify addresses for an anonymized customer.");
                    return false;
                }

                if (dto.IsDefault)
                {
                    await ClearConflictingDefaultsAsync(db, customerId, dto.AddressType, excludeId: null, cancellationToken);
                }

                created = _addressFactory.Create(
                    customerId,
                    NullIfWhiteSpace(dto.Label),
                    dto.AddressType,
                    dto.IsDefault,
                    dto.Name.Trim(),
                    NullIfWhiteSpace(dto.Company),
                    dto.AddressOne.Trim(),
                    NullIfWhiteSpace(dto.AddressTwo),
                    dto.TownCity.Trim(),
                    NullIfWhiteSpace(dto.CountyState),
                    NullIfWhiteSpace(dto.RegionCode)?.ToUpperInvariant(),
                    dto.PostalCode?.Trim() ?? string.Empty,
                    string.IsNullOrWhiteSpace(dto.Country) ? normalizedCountryCode : dto.Country.Trim(),
                    normalizedCountryCode,
                    NullIfWhiteSpace(dto.Phone));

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

        if ((dto.Name != null && string.IsNullOrWhiteSpace(dto.Name)) ||
            (dto.AddressOne != null && string.IsNullOrWhiteSpace(dto.AddressOne)) ||
            (dto.TownCity != null && string.IsNullOrWhiteSpace(dto.TownCity)) ||
            (dto.CountryCode != null && string.IsNullOrWhiteSpace(dto.CountryCode)))
        {
            result.AddErrorMessage("Name, street address, city, and country code cannot be empty.");
            return result;
        }

        if (ValidateMaxLengths(
                dto.Label,
                dto.Name,
                dto.Company,
                dto.AddressOne,
                dto.AddressTwo,
                dto.TownCity,
                dto.CountyState,
                dto.RegionCode,
                dto.PostalCode,
                dto.Country,
                dto.CountryCode,
                dto.Phone) is { } lengthError)
        {
            result.AddErrorMessage(lengthError);
            return result;
        }

        CustomerAddress? updated = null;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var customer = await db.Customers
                    .AsNoTracking()
                    .Where(c => c.Id == customerId)
                    .Select(c => new { c.IsAnonymized })
                    .FirstOrDefaultAsync(cancellationToken);
                if (customer == null)
                {
                    result.AddErrorMessage("Customer not found.");
                    return false;
                }

                if (customer.IsAnonymized)
                {
                    result.AddErrorMessage("Cannot modify addresses for an anonymized customer.");
                    return false;
                }

                var existing = await db.CustomerAddresses
                    .FirstOrDefaultAsync(a => a.Id == addressId && a.CustomerId == customerId, cancellationToken);
                if (existing == null)
                {
                    result.AddErrorMessage("Address not found.");
                    return false;
                }

                var nextCountryCode = dto.CountryCode != null
                    ? dto.CountryCode.Trim().ToUpperInvariant()
                    : existing.CountryCode;
                var countryChanged = dto.CountryCode != null &&
                    !string.Equals(existing.CountryCode, nextCountryCode, StringComparison.OrdinalIgnoreCase);
                var nextPostalCode = dto.PostalCode != null
                    ? dto.PostalCode.Trim()
                    : existing.PostalCode;

                if ((dto.PostalCode != null || dto.CountryCode != null) &&
                    !IsPostalCodeOptional(nextCountryCode) &&
                    string.IsNullOrWhiteSpace(nextPostalCode))
                {
                    result.AddErrorMessage("Postal code is required for the selected country.");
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

                if (countryChanged)
                {
                    existing.CountyState = NullIfWhiteSpace(dto.CountyState);
                    existing.CountyStateCode = NullIfWhiteSpace(dto.RegionCode)?.ToUpperInvariant();
                    existing.Country = string.IsNullOrWhiteSpace(dto.Country) ? nextCountryCode : dto.Country.Trim();
                }
                else
                {
                    if (dto.CountyState != null) existing.CountyState = dto.CountyState.Trim();
                    if (dto.RegionCode != null) existing.CountyStateCode = dto.RegionCode.Trim().ToUpperInvariant();
                    if (dto.Country != null) existing.Country = dto.Country.Trim();
                }

                if (dto.PostalCode != null) existing.PostalCode = nextPostalCode;
                if (dto.CountryCode != null) existing.CountryCode = nextCountryCode;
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
            var customerActive = await db.Customers.AnyAsync(c => c.Id == customerId && !c.IsAnonymized, cancellationToken);
            if (!customerActive)
            {
                return false;
            }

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

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsPostalCodeOptional(string? countryCode) =>
        !string.IsNullOrWhiteSpace(countryCode) &&
        CheckoutValidator.PostalCodeOptionalCountries.Contains(countryCode.Trim());

    private static string? ValidateMaxLengths(
        string? label,
        string? name,
        string? company,
        string? addressOne,
        string? addressTwo,
        string? townCity,
        string? countyState,
        string? regionCode,
        string? postalCode,
        string? country,
        string? countryCode,
        string? phone)
    {
        if (label != null && label.Trim().Length > MaxLabelLength)
            return $"Label cannot exceed {MaxLabelLength} characters.";
        if (name != null && name.Trim().Length > MaxNameLength)
            return $"Name cannot exceed {MaxNameLength} characters.";
        if (company != null && company.Trim().Length > MaxCompanyLength)
            return $"Company cannot exceed {MaxCompanyLength} characters.";
        if (addressOne != null && addressOne.Trim().Length > MaxAddressLineLength)
            return $"Address line 1 cannot exceed {MaxAddressLineLength} characters.";
        if (addressTwo != null && addressTwo.Trim().Length > MaxAddressLineLength)
            return $"Address line 2 cannot exceed {MaxAddressLineLength} characters.";
        if (townCity != null && townCity.Trim().Length > MaxTownCityLength)
            return $"City cannot exceed {MaxTownCityLength} characters.";
        if (countyState != null && countyState.Trim().Length > MaxCountyStateLength)
            return $"County / state cannot exceed {MaxCountyStateLength} characters.";
        if (regionCode != null && regionCode.Trim().Length > MaxRegionCodeLength)
            return $"Region code cannot exceed {MaxRegionCodeLength} characters.";
        if (postalCode != null && postalCode.Trim().Length > MaxPostalCodeLength)
            return $"Postal code cannot exceed {MaxPostalCodeLength} characters.";
        if (country != null && country.Trim().Length > MaxCountryLength)
            return $"Country cannot exceed {MaxCountryLength} characters.";
        if (countryCode != null && countryCode.Trim().Length > MaxCountryCodeLength)
            return $"Country code cannot exceed {MaxCountryCodeLength} characters.";
        if (phone != null && phone.Trim().Length > MaxPhoneLength)
            return $"Phone cannot exceed {MaxPhoneLength} characters.";

        return null;
    }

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
