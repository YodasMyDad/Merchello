using System.Text.RegularExpressions;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Service for validating checkout-related data.
/// </summary>
public partial class CheckoutValidator(
    IOptions<CheckoutSettings> checkoutSettings,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ILocalityCatalog? localityCatalog = null) : ICheckoutValidator
{
    private readonly CheckoutSettings _checkoutSettings = checkoutSettings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    /// <summary>
    /// ISO 3166-1 alpha-2 countries where postal codes are optional or not used (aligned with client validation.ts) (H28).
    /// </summary>
    public static readonly HashSet<string> PostalCodeOptionalCountries = new(StringComparer.OrdinalIgnoreCase)
    {
        "AE", "AG", "AO", "AW", "BF", "BI", "BJ", "BO", "BQ", "BS", "BW", "BZ",
        "CD", "CF", "CG", "CI", "CM", "CW", "DJ", "DM", "ER", "FJ", "GA", "GD",
        "GH", "GM", "GQ", "GY", "HK", "IE", "JM", "KI", "KM", "KN", "KP", "KW",
        "LC", "LY", "ML", "MO", "MR", "MS", "MU", "MW", "NR", "NU", "PA", "QA",
        "RW", "SB", "SC", "SL", "SO", "SR", "ST", "SX", "SY", "TD", "TG", "TK",
        "TL", "TO", "TT", "TV", "UG", "VU", "YE", "ZW"
    };

    /// <inheritdoc />
    public Dictionary<string, string> ValidateAddressRequest(SaveAddressesRequestDto request)
    {
        var cachedCheckout = _storeSettingsService?.GetCachedOrReadRuntimeSettings().Checkout;
        var billingPhoneRequired = cachedCheckout?.BillingPhoneRequired ?? _checkoutSettings.BillingPhoneRequired;
        var companyFieldMode = cachedCheckout?.CompanyFieldMode ?? _checkoutSettings.CompanyFieldMode;
        return ValidateAddressRequestCore(request, billingPhoneRequired, companyFieldMode);
    }

    /// <inheritdoc />
    public async Task<Dictionary<string, string>> ValidateAddressRequestAsync(
        SaveAddressesRequestDto request,
        CancellationToken ct = default)
    {
        var runtimeCheckout = _storeSettingsService != null
            ? (await _storeSettingsService.GetRuntimeSettingsAsync(ct)).Checkout
            : _checkoutSettings;

        var errors = ValidateAddressRequestCore(
            request,
            runtimeCheckout.BillingPhoneRequired,
            runtimeCheckout.CompanyFieldMode);

        // Validate state/region when the destination country has defined regions (H28)
        if (localityCatalog != null)
        {
            if (request.BillingAddress != null &&
                !string.IsNullOrWhiteSpace(request.BillingAddress.CountryCode))
            {
                await ValidateSubdivisionAsync(request.BillingAddress, "billing", errors, ct);
            }

            if (!request.IsLocalPickup &&
                !request.ShippingSameAsBilling &&
                request.ShippingAddress != null &&
                !string.IsNullOrWhiteSpace(request.ShippingAddress.CountryCode))
            {
                await ValidateSubdivisionAsync(request.ShippingAddress, "shipping", errors, ct);
            }
        }

        return errors;
    }

    private async Task ValidateSubdivisionAsync(
        AddressDto address,
        string prefix,
        Dictionary<string, string> errors,
        CancellationToken ct)
    {
        var regions = await localityCatalog!.GetRegionsAsync(address.CountryCode!.Trim(), ct);
        if (regions.Count == 0)
        {
            return;
        }

        var rawCode = address.RegionCode?.Trim();
        var rawName = address.CountyState?.Trim();
        if (string.IsNullOrWhiteSpace(rawCode) && string.IsNullOrWhiteSpace(rawName))
        {
            errors[$"{prefix}.regionCode"] = "State or region is required.";
            return;
        }

        var matched = !string.IsNullOrWhiteSpace(rawCode)
            ? regions.FirstOrDefault(r =>
                string.Equals(r.RegionCode, rawCode, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(r.Name, rawCode, StringComparison.OrdinalIgnoreCase))
            : null;

        matched ??= !string.IsNullOrWhiteSpace(rawName)
            ? regions.FirstOrDefault(r =>
                string.Equals(r.RegionCode, rawName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(r.Name, rawName, StringComparison.OrdinalIgnoreCase))
            : null;

        if (matched == null)
        {
            errors[$"{prefix}.regionCode"] = "Please select a valid state or region.";
            return;
        }

        // Normalize canonical subdivision code so downstream tax, shipping, and exclusion checks match reliably.
        address.RegionCode = matched.RegionCode;
        if (string.IsNullOrWhiteSpace(address.CountyState))
        {
            address.CountyState = matched.Name;
        }
    }

    private Dictionary<string, string> ValidateAddressRequestCore(
        SaveAddressesRequestDto request,
        bool billingPhoneRequired,
        CheckoutFieldRequirement companyFieldMode = CheckoutFieldRequirement.Optional)
    {
        var errors = new Dictionary<string, string>();

        // Email validation
        if (string.IsNullOrWhiteSpace(request.Email))
        {
            errors["email"] = "Email is required.";
        }
        else if (!IsValidEmail(request.Email))
        {
            errors["email"] = "Please enter a valid email address.";
        }

        // Billing address validation
        if (request.BillingAddress == null)
        {
            errors["billingAddress"] = "Billing address is required.";
        }
        else
        {
            var billingErrors = ValidateAddressCore(request.BillingAddress, "billing", billingPhoneRequired, companyFieldMode);
            foreach (var error in billingErrors)
            {
                errors[error.Key] = error.Value;
            }
        }

        // Shipping address validation (if not same as billing and not local pickup)
        if (!request.IsLocalPickup && !request.ShippingSameAsBilling)
        {
            if (request.ShippingAddress == null)
            {
                errors["shippingAddress"] = "Shipping address is required.";
            }
            else
            {
                var shippingErrors = ValidateAddressCore(request.ShippingAddress, "shipping", billingPhoneRequired, companyFieldMode);
                foreach (var error in shippingErrors)
                {
                    errors[error.Key] = error.Value;
                }
            }
        }

        return errors;
    }

    /// <inheritdoc />
    public Dictionary<string, string> ValidateAddress(AddressDto address, string prefix)
    {
        var cachedCheckout = _storeSettingsService?.GetCachedOrReadRuntimeSettings().Checkout ?? _checkoutSettings;
        return ValidateAddressCore(address, prefix, cachedCheckout.BillingPhoneRequired, cachedCheckout.CompanyFieldMode);
    }

    private static Dictionary<string, string> ValidateAddressCore(
        AddressDto address,
        string prefix,
        bool billingPhoneRequired,
        CheckoutFieldRequirement companyFieldMode)
    {
        var errors = new Dictionary<string, string>();

        if (string.IsNullOrWhiteSpace(address.Name))
        {
            errors[$"{prefix}.name"] = "Name is required.";
        }
        else if (address.Name.Trim().Length > 200)
        {
            errors[$"{prefix}.name"] = "Name must be 200 characters or fewer.";
        }

        if (companyFieldMode == CheckoutFieldRequirement.Required && string.IsNullOrWhiteSpace(address.Company))
        {
            errors[$"{prefix}.company"] = "Company is required.";
        }
        else if (!string.IsNullOrWhiteSpace(address.Company) && address.Company.Trim().Length > 200)
        {
            errors[$"{prefix}.company"] = "Company must be 200 characters or fewer.";
        }

        if (string.IsNullOrWhiteSpace(address.AddressOne))
        {
            errors[$"{prefix}.addressOne"] = "Address is required.";
        }
        else if (address.AddressOne.Trim().Length > 500)
        {
            errors[$"{prefix}.addressOne"] = "Address must be 500 characters or fewer.";
        }

        if (!string.IsNullOrWhiteSpace(address.AddressTwo) && address.AddressTwo.Trim().Length > 500)
        {
            errors[$"{prefix}.addressTwo"] = "Address line 2 must be 500 characters or fewer.";
        }

        if (string.IsNullOrWhiteSpace(address.TownCity))
        {
            errors[$"{prefix}.townCity"] = "City is required.";
        }
        else if (address.TownCity.Trim().Length > 200)
        {
            errors[$"{prefix}.townCity"] = "City must be 200 characters or fewer.";
        }

        if (!string.IsNullOrWhiteSpace(address.CountyState) && address.CountyState.Trim().Length > 200)
        {
            errors[$"{prefix}.countyState"] = "State or county must be 200 characters or fewer.";
        }

        if (!string.IsNullOrWhiteSpace(address.RegionCode) && address.RegionCode.Trim().Length > 20)
        {
            errors[$"{prefix}.regionCode"] = "State or region code must be 20 characters or fewer.";
        }

        if (!string.IsNullOrWhiteSpace(address.Country) && address.Country.Trim().Length > 100)
        {
            errors[$"{prefix}.country"] = "Country must be 100 characters or fewer.";
        }

        if (string.IsNullOrWhiteSpace(address.CountryCode))
        {
            errors[$"{prefix}.countryCode"] = "Country is required.";
        }
        else if (address.CountryCode.Trim().Length > 10)
        {
            errors[$"{prefix}.countryCode"] = "Country code must be 10 characters or fewer.";
        }

        var postalCodeOptional = !string.IsNullOrWhiteSpace(address.CountryCode) &&
                                 PostalCodeOptionalCountries.Contains(address.CountryCode.Trim());
        if (!postalCodeOptional && string.IsNullOrWhiteSpace(address.PostalCode))
        {
            errors[$"{prefix}.postalCode"] = "Postal code is required.";
        }
        else if (!string.IsNullOrWhiteSpace(address.PostalCode) && address.PostalCode.Trim().Length > 20)
        {
            errors[$"{prefix}.postalCode"] = "Postal code must be 20 characters or fewer.";
        }

        if (!string.IsNullOrWhiteSpace(address.Email) && address.Email.Trim().Length > 254)
        {
            errors[$"{prefix}.email"] = "Email must be 254 characters or fewer.";
        }

        // Billing phone can be required by checkout settings.
        var requirePhone = billingPhoneRequired && prefix.Equals("billing", StringComparison.OrdinalIgnoreCase);
        if (requirePhone && string.IsNullOrWhiteSpace(address.Phone))
        {
            errors[$"{prefix}.phone"] = "Phone number is required.";
        }
        else if (!string.IsNullOrWhiteSpace(address.Phone) && address.Phone.Trim().Length > 50)
        {
            errors[$"{prefix}.phone"] = "Phone number must be 50 characters or fewer.";
        }
        else if (!string.IsNullOrWhiteSpace(address.Phone) && !PhoneRegex().IsMatch(address.Phone))
        {
            errors[$"{prefix}.phone"] = "Please enter a valid phone number.";
        }

        return errors;
    }

    /// <inheritdoc />
    public bool IsValidEmail(string? email) =>
        !string.IsNullOrWhiteSpace(email) && EmailRegex().IsMatch(email);

    /// <inheritdoc />
    public Dictionary<string, string> ValidateShippingSelections(List<OrderGroup> groups, Dictionary<Guid, string> selections)
    {
        var errors = new Dictionary<string, string>();
        var warehouseCounts = BuildWarehouseGroupCounts(groups);
        var reservedGroupKeys = BuildReservedGroupKeys(groups);

        foreach (var group in groups)
        {
            if (!group.AvailableShippingOptions.Any())
            {
                errors[group.GroupId.ToString()] = $"No shipping methods are available for {group.GroupName}.";
                continue;
            }

            var allowWarehouseFallback = group.WarehouseId.HasValue &&
                warehouseCounts.GetValueOrDefault(group.WarehouseId.Value, 0) == 1;
            var selectionKey = ResolveSelectionKey(group, selections, allowWarehouseFallback, reservedGroupKeys);

            if (string.IsNullOrEmpty(selectionKey))
            {
                errors[group.GroupId.ToString()] = $"Please select a shipping method for {group.GroupName}.";
                continue;
            }

            if (!group.AvailableShippingOptions.Any(o => o.SelectionKey == selectionKey))
            {
                errors[group.GroupId.ToString()] = $"Invalid shipping option selected for {group.GroupName}.";
            }
        }

        return errors;
    }

    /// <inheritdoc />
    public Dictionary<Guid, string> AugmentShippingSelections(List<OrderGroup> groups, Dictionary<Guid, string> selections)
    {
        var augmented = new Dictionary<Guid, string>();
        var warehouseCounts = BuildWarehouseGroupCounts(groups);
        var reservedGroupKeys = BuildReservedGroupKeys(groups);

        foreach (var group in groups)
        {
            var isUniqueWarehouse = group.WarehouseId.HasValue &&
                warehouseCounts.GetValueOrDefault(group.WarehouseId.Value, 0) == 1;
            var selectedKey = ResolveSelectionKey(group, selections, isUniqueWarehouse, reservedGroupKeys);
            if (string.IsNullOrEmpty(selectedKey)) continue;

            augmented[group.GroupId] = selectedKey;
            // Only mirror under WarehouseId when a single group belongs to that warehouse
            // so multiple groups from the same warehouse do not overwrite each other.
            if (isUniqueWarehouse)
            {
                augmented[group.WarehouseId!.Value] = selectedKey;
            }
        }

        return augmented;
    }

    private static Dictionary<Guid, int> BuildWarehouseGroupCounts(List<OrderGroup> groups) =>
        groups
            .Where(g => g.WarehouseId.HasValue)
            .GroupBy(g => g.WarehouseId!.Value)
            .ToDictionary(g => g.Key, g => g.Count());

    private static HashSet<Guid> BuildReservedGroupKeys(List<OrderGroup> groups)
    {
        var keys = new HashSet<Guid>();
        foreach (var group in groups)
        {
            keys.Add(group.GroupId);
            if (group.WarehouseId.HasValue)
            {
                keys.Add(group.WarehouseId.Value);
            }
        }
        return keys;
    }

    /// <summary>
    /// Resolves a shipping selection key for a group using safe fallback lookup:
    /// GroupId, then WarehouseId (only when warehouse maps to one group),
    /// then unreserved selection keys matching this group's available options.
    /// </summary>
    private static string? ResolveSelectionKey(
        OrderGroup group,
        Dictionary<Guid, string> selections,
        bool allowWarehouseFallback,
        HashSet<Guid> reservedGroupKeys)
    {
        // Try 1: lookup by GroupId
        if (selections.TryGetValue(group.GroupId, out var foundById) && !string.IsNullOrEmpty(foundById))
            return foundById;

        // Try 2: lookup by WarehouseId (only when this warehouse has a single group)
        if (allowWarehouseFallback &&
            group.WarehouseId.HasValue &&
            selections.TryGetValue(group.WarehouseId.Value, out var foundByWarehouse) &&
            !string.IsNullOrEmpty(foundByWarehouse))
            return foundByWarehouse;

        // Try 3: search ONLY unreserved selection keys (never steal another group's explicit selection)
        var availableSelectionKeys = group.AvailableShippingOptions.Select(o => o.SelectionKey).ToHashSet();
        var matchingSelection = selections.FirstOrDefault(kvp =>
            !reservedGroupKeys.Contains(kvp.Key) &&
            !string.IsNullOrEmpty(kvp.Value) &&
            availableSelectionKeys.Contains(kvp.Value));

        return !string.IsNullOrEmpty(matchingSelection.Value) ? matchingSelection.Value : null;
    }

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.IgnoreCase)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"^\+?[\d\s\-()]*\d[\d\s\-()]*$")]
    private static partial Regex PhoneRegex();
}
