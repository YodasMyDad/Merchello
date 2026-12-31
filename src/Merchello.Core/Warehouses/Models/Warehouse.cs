using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Text.Json;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Suppliers.Models;

namespace Merchello.Core.Warehouses.Models;

public class Warehouse
{
    /// <summary>
    /// Warehouse Id
    /// </summary>
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    /// <summary>
    /// The supplier that owns this warehouse (optional)
    /// </summary>
    public Guid? SupplierId { get; set; }

    /// <summary>
    /// Navigation property to the owning supplier
    /// </summary>
    public virtual Supplier? Supplier { get; set; }

    /// <summary>
    /// Optional override for fulfilment provider (overrides supplier default)
    /// </summary>
    public Guid? FulfilmentProviderConfigurationId { get; set; }

    /// <summary>
    /// Navigation property to the fulfilment provider configuration
    /// </summary>
    public virtual FulfilmentProviderConfiguration? FulfilmentProviderConfiguration { get; set; }

    /// <summary>
    /// Warehouse name
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Warehouse code for reference
    /// </summary>
    public string? Code { get; set; }

    /// <summary>
    /// The warehouse shipping origin address
    /// </summary>
    public Address Address { get; set; } = new();

    /// <summary>
    /// Shipping options available from this warehouse
    /// </summary>
    public virtual ICollection<ShippingOption> ShippingOptions { get; set; } = [];

    /// <summary>
    /// Regions that this warehouse is able (or unable) to service
    /// </summary>
    public string? ServiceRegionsJson { get; set; }

    /// <summary>
    /// JSON-serialized per-provider shipping configs for this warehouse.
    /// </summary>
    public string? ProviderConfigsJson { get; set; }

    /// <summary>
    /// Whether customers may choose Click &amp; Collect local pickup at this warehouse/store location.
    /// Defaults to false for backward compatibility.
    /// </summary>
    public bool AllowLocalPickup { get; set; }

    /// <summary>
    /// Merchant instructions shown to customers at checkout, on order status pages, and in ready-for-pickup emails.
    /// </summary>
    public string? PickupInstructions { get; set; }

    /// <summary>
    /// Human-readable estimated preparation time label (e.g., "Usually ready in 2 hours").
    /// </summary>
    public string? ExpectedReadyTimeLabel { get; set; }

    /// <summary>
    /// JSON-serialized weekly Click &amp; Collect pickup operating hours (<see cref="WarehousePickupHoursEntry"/> list).
    /// </summary>
    public string? PickupOperatingHoursJson { get; set; }

    /// <summary>
    /// A collection of ProductRootWarehouse objects representing the association
    /// between products and the warehouse for storage, including priority information.
    /// </summary>
    public ICollection<ProductRootWarehouse> ProductRootWarehouses { get; set; } = [];

    /// <summary>
    /// Stock levels for product variants stored at this warehouse
    /// </summary>
    public virtual ICollection<ProductWarehouse> ProductWarehouses { get; set; } = [];

    /// <summary>
    /// Update date
    /// </summary>
    public DateTime DateUpdated { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Create date
    /// </summary>
    public DateTime DateCreated { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// The fully qualified namespace to the calculation class to handle automation
    /// </summary>
    public string? AutomationMethod { get; set; }

    /// <summary>
    /// General use extended data for storing additional warehouse data
    /// </summary>
    public Dictionary<string, object> ExtendedData { get; set; } = [];

    [NotMapped]
    public List<WarehouseServiceRegion> ServiceRegions =>
        string.IsNullOrEmpty(ServiceRegionsJson) ? [] :
        JsonSerializer.Deserialize<List<WarehouseServiceRegion>>(ServiceRegionsJson) ?? [];

    public void SetServiceRegions(List<WarehouseServiceRegion>? regions) =>
        ServiceRegionsJson = regions is { Count: > 0 } ? JsonSerializer.Serialize(regions) : null;

    [NotMapped]
    public List<WarehouseProviderConfig> ProviderConfigs =>
        string.IsNullOrEmpty(ProviderConfigsJson) ? [] :
        JsonSerializer.Deserialize<List<WarehouseProviderConfig>>(ProviderConfigsJson) ?? [];

    public void SetProviderConfigs(List<WarehouseProviderConfig>? configs) =>
        ProviderConfigsJson = configs is { Count: > 0 } ? JsonSerializer.Serialize(configs) : null;

    [NotMapped]
    public List<WarehousePickupHoursEntry> PickupOperatingHours =>
        string.IsNullOrEmpty(PickupOperatingHoursJson) ? [] :
        JsonSerializer.Deserialize<List<WarehousePickupHoursEntry>>(PickupOperatingHoursJson) ?? [];

    public void SetPickupOperatingHours(List<WarehousePickupHoursEntry>? hours) =>
        PickupOperatingHoursJson = hours is { Count: > 0 } ? JsonSerializer.Serialize(hours) : null;

    public bool CanServeRegion(string countryCode, string? regionCode = null)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return false;
        }

        var regions = ServiceRegions;
        if (regions == null || regions.Count == 0)
        {
            return true;
        }

        var normalizedCountry = countryCode.Trim().ToUpperInvariant();
        var normalizedState = string.IsNullOrWhiteSpace(regionCode) ? null : regionCode.Trim().ToUpperInvariant();

        // Evaluate strictly by specificity:
        // State Exclude > State Include > Country Exclude > Country Include > Wildcard Exclude > Wildcard Include

        // 1. Country + state/province rules
        if (normalizedState != null)
        {
            var stateRules = regions
                .Where(r => string.Equals(r.CountryCode?.Trim(), normalizedCountry, StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(r.RegionCode) &&
                            string.Equals(r.RegionCode.Trim(), normalizedState, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (stateRules.Count > 0)
            {
                return !stateRules.Any(r => r.IsExcluded);
            }
        }

        // 2. Country-level rules (wildcard "*" must NOT override country exclusions)
        var countryRules = regions
            .Where(r => string.Equals(r.CountryCode?.Trim(), normalizedCountry, StringComparison.OrdinalIgnoreCase) &&
                        string.IsNullOrWhiteSpace(r.RegionCode))
            .ToList();

        if (countryRules.Count > 0)
        {
            return !countryRules.Any(r => r.IsExcluded);
        }

        // 3. Wildcard country with specific state/province rules (if any)
        if (normalizedState != null)
        {
            var wildcardStateRules = regions
                .Where(r => string.Equals(r.CountryCode?.Trim(), "*", StringComparison.Ordinal) &&
                            !string.IsNullOrWhiteSpace(r.RegionCode) &&
                            string.Equals(r.RegionCode.Trim(), normalizedState, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (wildcardStateRules.Count > 0)
            {
                return !wildcardStateRules.Any(r => r.IsExcluded);
            }
        }

        // 4. Wildcard country-level rules (Wildcard Exclude > Wildcard Include)
        var wildcardRules = regions
            .Where(r => string.Equals(r.CountryCode?.Trim(), "*", StringComparison.Ordinal) &&
                        string.IsNullOrWhiteSpace(r.RegionCode))
            .ToList();

        if (wildcardRules.Count > 0)
        {
            return !wildcardRules.Any(r => r.IsExcluded);
        }

        return false;
    }

    /// <summary>
    /// Returns true if this warehouse can serve the country as a whole or at least one specific
    /// state/region within that country.
    /// </summary>
    public bool CanServeCountry(string countryCode)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return false;
        }

        if (CanServeRegion(countryCode))
        {
            return true;
        }

        var normalizedCountry = countryCode.Trim().ToUpperInvariant();
        return ServiceRegions.Any(r =>
            string.Equals(r.CountryCode?.Trim(), normalizedCountry, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(r.RegionCode) &&
            !r.IsExcluded &&
            CanServeRegion(normalizedCountry, r.RegionCode));
    }
}
