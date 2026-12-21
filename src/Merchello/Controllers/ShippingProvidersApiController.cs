using System.Text.Json;
using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Dtos;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.Controllers;

/// <summary>
/// API controller for managing shipping providers in the backoffice
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class ShippingProvidersApiController(
    IShippingProviderManager providerManager,
    IWarehouseService warehouseService,
    IShippingOptionService shippingOptionService,
    IOptions<MerchelloSettings> merchelloSettings,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IMerchelloPermissionEvaluator? permissionEvaluator = null,
    IBackOfficeSecurityAccessor? backOfficeSecurityAccessor = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IAuthorizationHelper? authorizationHelper = null) : MerchelloApiControllerBase
{
    private readonly MerchelloSettings _settings = merchelloSettings.Value;

    private async Task<IActionResult?> EnsureGlobalMutationAllowedAsync(CancellationToken cancellationToken)
    {
        if (!GlobalResourceAuthorizationHelper.RequiresGlobalMutationAuthorization(storeContext))
        {
            return null;
        }

        var canMutateGlobal = await GlobalResourceAuthorizationHelper.CanMutateGlobalResourceAsync(
            permissionEvaluator,
            backOfficeSecurityAccessor,
            multiStoreService,
            authorizationHelper,
            User,
            cancellationToken);
        return canMutateGlobal ? null : Forbid();
    }

    private async Task<IActionResult?> EnsureProviderScopeAllowedAsync(
        Guid? existingProviderStoreId,
        CancellationToken cancellationToken)
    {
        if (!GlobalResourceAuthorizationHelper.RequiresGlobalProviderAuthorization(existingProviderStoreId, storeContext))
        {
            return null;
        }

        var canMutateGlobal = await GlobalResourceAuthorizationHelper.CanMutateGlobalResourceAsync(
            permissionEvaluator,
            backOfficeSecurityAccessor,
            multiStoreService,
            authorizationHelper,
            User,
            cancellationToken);
        return canMutateGlobal ? null : Forbid();
    }

    private async Task<string> GetStoreCurrencyCodeAsync(CancellationToken ct)
    {
        if (storeSettingsService == null)
        {
            return _settings.StoreCurrencyCode;
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        return string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode)
            ? _settings.StoreCurrencyCode
            : runtime.Merchello.StoreCurrencyCode;
    }
    /// <summary>
    /// Get all available shipping providers discovered from assemblies
    /// </summary>
    [HttpGet("shipping-providers/available")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<List<ShippingProviderDto>>(StatusCodes.Status200OK)]
    public async Task<List<ShippingProviderDto>> GetAvailableProviders(CancellationToken cancellationToken = default)
    {
        var providers = await providerManager.GetProvidersAsync(cancellationToken);
        return providers.Select(MapToProviderDto).ToList();
    }

    /// <summary>
    /// Get all configured shipping provider settings
    /// </summary>
    [HttpGet("shipping-providers")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<List<ShippingProviderConfigurationDto>>(StatusCodes.Status200OK)]
    public async Task<List<ShippingProviderConfigurationDto>> GetProviderConfigurations(CancellationToken cancellationToken = default)
    {
        var providers = await providerManager.GetProvidersAsync(cancellationToken);

        var ordered = providers
            .Where(p => p.Configuration != null)
            .OrderBy(p => p.SortOrder)
            .ToList();

        List<ShippingProviderConfigurationDto> result = [];
        foreach (var provider in ordered)
        {
            result.Add(await MapToConfigurationDtoAsync(provider.Configuration!, provider, cancellationToken));
        }

        return result;
    }

    /// <summary>
    /// Get a specific shipping provider configuration by ID
    /// </summary>
    [HttpGet("shipping-providers/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<ShippingProviderConfigurationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetProviderConfiguration(Guid id, CancellationToken cancellationToken = default)
    {
        var providers = await providerManager.GetProvidersAsync(cancellationToken);
        var provider = providers.FirstOrDefault(p => p.Configuration?.Id == id);

        if (provider?.Configuration == null)
        {
            return NotFound();
        }

        return Ok(await MapToConfigurationDtoAsync(provider.Configuration, provider, cancellationToken));
    }

    /// <summary>
    /// Get configuration fields for a shipping provider
    /// </summary>
    [HttpGet("shipping-providers/{key}/fields")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<List<ProviderConfigurationFieldDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetProviderFields(string key, CancellationToken cancellationToken = default)
    {
        var provider = await providerManager.GetProviderAsync(key, requireEnabled: false, cancellationToken);
        if (provider == null)
        {
            return NotFound($"Provider '{key}' not found.");
        }

        var fields = await provider.Provider.GetConfigurationFieldsAsync(cancellationToken);
        var result = fields.Select(MapToFieldDto).ToList();

        return Ok(result);
    }

    /// <summary>
    /// Create a new shipping provider configuration (enable a provider)
    /// </summary>
    [HttpPost("shipping-providers")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<ShippingProviderConfigurationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CreateProviderConfiguration(
        [FromBody] CreateShippingProviderDto request,
        CancellationToken cancellationToken = default)
    {
        if (await EnsureGlobalMutationAllowedAsync(cancellationToken) is { } forbidden)
        {
            return forbidden;
        }

        var provider = await providerManager.GetProviderAsync(request.ProviderKey, requireEnabled: false, cancellationToken);
        if (provider == null)
        {
            return NotFound($"Provider '{request.ProviderKey}' not found.");
        }

        if (provider.Configuration != null)
        {
            return BadRequest($"Provider '{request.ProviderKey}' is already configured.");
        }

        var allProviders = await providerManager.GetProvidersAsync(cancellationToken);
        var configuredProviders = allProviders.Where(p => p.Configuration != null).ToList();

        string? settingsJson = null;
        if (request.Configuration != null)
        {
            var createFields = (await provider.Provider.GetConfigurationFieldsAsync(cancellationToken)).ToList();
            var filteredCreateConfig = ProviderSettingsMaskingHelper.FilterToDeclaredKeys(request.Configuration, createFields);
            settingsJson = JsonSerializer.Serialize(filteredCreateConfig);
        }

        var configuration = new ShippingProviderConfiguration
        {
            ProviderKey = request.ProviderKey,
            DisplayName = request.DisplayName ?? provider.Metadata.DisplayName,
            IsEnabled = request.IsEnabled,
            SettingsJson = settingsJson,
            SortOrder = configuredProviders.GetNextSortOrder(p => p.Configuration!.SortOrder)
        };

        var result = await providerManager.SaveConfigurationAsync(configuration, cancellationToken);

        var updatedProvider = await providerManager.GetProviderAsync(request.ProviderKey, requireEnabled: false, cancellationToken);
        return Ok(await MapToConfigurationDtoAsync(updatedProvider?.Configuration ?? result, updatedProvider, cancellationToken));
    }

    /// <summary>
    /// Update a shipping provider configuration
    /// </summary>
    [HttpPut("shipping-providers/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<ShippingProviderConfigurationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateProviderConfiguration(
        Guid id,
        [FromBody] UpdateShippingProviderDto request,
        CancellationToken cancellationToken = default)
    {
        if (await EnsureGlobalMutationAllowedAsync(cancellationToken) is { } forbidden)
        {
            return forbidden;
        }

        var providers = await providerManager.GetProvidersAsync(cancellationToken);
        var provider = providers.FirstOrDefault(p => p.Configuration?.Id == id);

        if (provider?.Configuration == null)
        {
            return NotFound();
        }

        var existingConfiguration = provider.Configuration;
        var updatedSettingsJson = existingConfiguration.SettingsJson;
        var crossingGlobalToStore = ProviderSettingsMaskingHelper.IsCrossingGlobalToStoreOverride(
            existingConfiguration.StoreId,
            storeContext);

        if (request.Configuration != null || crossingGlobalToStore)
        {
            var fields = (await provider.Provider.GetConfigurationFieldsAsync(cancellationToken)).ToList();
            var sensitiveKeys = ProviderSettingsMaskingHelper.GetSensitiveKeys(fields);
            var existingValues = ProviderSettingsMaskingHelper.ParseSettingsAsStrings(existingConfiguration.SettingsJson);

            if (request.Configuration == null)
            {
                if (crossingGlobalToStore &&
                    ProviderSettingsMaskingHelper.HasStoredSensitiveValuesNotReentered(null, existingValues, sensitiveKeys))
                {
                    return BadRequest("Cannot inherit global provider credentials into a store override. Please enter credentials for this store.");
                }
            }
            else
            {
                var filteredSubmitted = ProviderSettingsMaskingHelper.FilterToDeclaredKeys(request.Configuration, fields);
                var targetChanged = ProviderSettingsMaskingHelper.HasConnectionTargetChanged(
                    filteredSubmitted,
                    existingValues,
                    fields);

                if (crossingGlobalToStore &&
                    (ProviderSettingsMaskingHelper.HasMaskedSensitiveValues(filteredSubmitted, sensitiveKeys) ||
                     ProviderSettingsMaskingHelper.HasStoredSensitiveValuesNotReentered(filteredSubmitted, existingValues, sensitiveKeys)))
                {
                    return BadRequest("Cannot inherit global provider credentials into a store override. Please enter credentials for this store.");
                }

                if (targetChanged &&
                    (ProviderSettingsMaskingHelper.HasMaskedSensitiveValues(filteredSubmitted, sensitiveKeys) ||
                     ProviderSettingsMaskingHelper.HasStoredSensitiveValuesNotReentered(filteredSubmitted, existingValues, sensitiveKeys)))
                {
                    return BadRequest("Credentials must be re-entered when changing the provider target host or endpoint URL.");
                }

                var mergedValues = ProviderSettingsMaskingHelper.MergeWithExistingSecrets(
                    filteredSubmitted,
                    (crossingGlobalToStore || targetChanged) ? null : existingValues,
                    sensitiveKeys);
                updatedSettingsJson = JsonSerializer.Serialize(mergedValues);
            }
        }

        var updatedConfiguration = new ShippingProviderConfiguration
        {
            Id = existingConfiguration.Id,
            ProviderKey = existingConfiguration.ProviderKey,
            DisplayName = request.DisplayName ?? existingConfiguration.DisplayName,
            IsEnabled = request.IsEnabled ?? existingConfiguration.IsEnabled,
            SettingsJson = updatedSettingsJson,
            SortOrder = existingConfiguration.SortOrder,
            CreateDate = existingConfiguration.CreateDate,
            UpdateDate = existingConfiguration.UpdateDate
        };

        var result = await providerManager.SaveConfigurationAsync(updatedConfiguration, cancellationToken);

        var updatedProvider = await providerManager.GetProviderAsync(provider.Metadata.Key, requireEnabled: false, cancellationToken);
        return Ok(await MapToConfigurationDtoAsync(updatedProvider?.Configuration ?? result, updatedProvider, cancellationToken));
    }

    /// <summary>
    /// Delete a shipping provider configuration
    /// </summary>
    [HttpDelete("shipping-providers/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteProviderConfiguration(Guid id, CancellationToken cancellationToken = default)
    {
        if (await EnsureGlobalMutationAllowedAsync(cancellationToken) is { } forbidden)
        {
            return forbidden;
        }

        var success = await providerManager.DeleteConfigurationAsync(id, cancellationToken);
        if (!success)
        {
            return NotFound();
        }

        return NoContent();
    }

    /// <summary>
    /// Toggle shipping provider enabled status
    /// </summary>
    [HttpPut("shipping-providers/{id:guid}/toggle")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<ShippingProviderConfigurationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ToggleProvider(
        Guid id,
        [FromBody] ToggleShippingProviderDto request,
        CancellationToken cancellationToken = default)
    {
        if (await EnsureGlobalMutationAllowedAsync(cancellationToken) is { } forbidden)
        {
            return forbidden;
        }

        var providersBefore = await providerManager.GetProvidersAsync(cancellationToken);
        var providerKey = providersBefore.FirstOrDefault(p => p.Configuration?.Id == id)?.Metadata.Key;

        var success = await providerManager.SetProviderEnabledAsync(id, request.IsEnabled, cancellationToken);
        if (!success)
        {
            return NotFound();
        }

        var provider = !string.IsNullOrWhiteSpace(providerKey)
            ? await providerManager.GetProviderAsync(providerKey, requireEnabled: false, cancellationToken)
            : (await providerManager.GetProvidersAsync(cancellationToken)).FirstOrDefault(p => p.Configuration?.Id == id);

        if (provider?.Configuration == null)
        {
            return NotFound();
        }

        return Ok(await MapToConfigurationDtoAsync(provider.Configuration, provider, cancellationToken));
    }

    /// <summary>
    /// Reorder shipping providers
    /// </summary>
    [HttpPut("shipping-providers/reorder")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ReorderProviders(
        [FromBody] ReorderShippingProvidersDto request,
        CancellationToken cancellationToken = default)
    {
        if (await EnsureGlobalMutationAllowedAsync(cancellationToken) is { } forbidden)
        {
            return forbidden;
        }

        if (request.OrderedIds == null || request.OrderedIds.Count == 0)
        {
            return BadRequest("OrderedIds is required.");
        }

        var result = await providerManager.UpdateSortOrderAsync(request.OrderedIds, cancellationToken);
        if (!result.Success)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Failed to reorder shipping providers.");
        }

        return Ok();
    }

    /// <summary>
    /// Get method configuration fields and capabilities for a provider.
    /// Used by UI to render the correct config form when adding/editing shipping methods.
    /// </summary>
    [HttpGet("shipping-providers/{providerKey}/method-config")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrSettingsWriteOrProvidersManage)]
    [ProducesResponseType<ProviderMethodConfigDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetMethodConfig(string providerKey, CancellationToken cancellationToken = default)
    {
        var provider = await providerManager.GetProviderAsync(providerKey, requireEnabled: false, cancellationToken);
        if (provider == null)
        {
            return NotFound($"Provider '{providerKey}' not found.");
        }

        var fields = await provider.Provider.GetMethodConfigFieldsAsync(cancellationToken);

        return Ok(new ProviderMethodConfigDto
        {
            ProviderKey = providerKey,
            DisplayName = provider.Metadata.DisplayName,
            Fields = fields.Select(MapToFieldDto).ToList(),
            Capabilities = new ProviderConfigCapabilitiesDto
            {
                HasLocationBasedCosts = provider.Metadata.ConfigCapabilities.HasLocationBasedCosts,
                HasWeightTiers = provider.Metadata.ConfigCapabilities.HasWeightTiers,
                UsesLiveRates = provider.Metadata.ConfigCapabilities.UsesLiveRates,
                RequiresGlobalConfig = provider.Metadata.ConfigCapabilities.RequiresGlobalConfig
            }
        });
    }

    /// <summary>
    /// Get providers available for adding shipping methods to a warehouse.
    /// FlatRate is always available; others require global configuration.
    /// </summary>
    [HttpGet("shipping-providers/available-for-warehouse")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrSettingsWriteOrProvidersManage)]
    [ProducesResponseType<List<AvailableProviderDto>>(StatusCodes.Status200OK)]
    public async Task<List<AvailableProviderDto>> GetAvailableForWarehouse(CancellationToken cancellationToken = default)
    {
        var allProviders = await providerManager.GetProvidersAsync(cancellationToken);

        return allProviders.Select(p => new AvailableProviderDto
        {
            Key = p.Metadata.Key,
            DisplayName = p.Metadata.DisplayName,
            Icon = p.Metadata.Icon,
            IconSvg = p.Metadata.IconSvg ?? ProviderBrandLogoCatalog.GetShippingProviderIconSvg(p.Metadata.Key),
            Description = p.Metadata.Description,
            IsAvailable = !p.Metadata.ConfigCapabilities.RequiresGlobalConfig || p.Configuration != null,
            RequiresSetup = p.Metadata.ConfigCapabilities.RequiresGlobalConfig && p.Configuration == null,
            Capabilities = new ProviderConfigCapabilitiesDto
            {
                HasLocationBasedCosts = p.Metadata.ConfigCapabilities.HasLocationBasedCosts,
                HasWeightTiers = p.Metadata.ConfigCapabilities.HasWeightTiers,
                UsesLiveRates = p.Metadata.ConfigCapabilities.UsesLiveRates,
                RequiresGlobalConfig = p.Metadata.ConfigCapabilities.RequiresGlobalConfig
            }
        }).ToList();
    }

    /// <summary>
    /// Test a shipping provider configuration with sample data.
    /// Allows users to verify their API credentials and configuration are working correctly.
    /// </summary>
    [HttpPost("shipping-providers/{id:guid}/test")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<TestShippingProviderResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> TestProvider(
        Guid id,
        [FromBody] TestShippingProviderDto request,
        CancellationToken cancellationToken = default)
    {
        // 1. Get the provider configuration
        var providers = await providerManager.GetProvidersAsync(cancellationToken);
        var provider = providers.FirstOrDefault(p => p.Configuration?.Id == id);

        if (provider?.Configuration == null)
        {
            return NotFound("Provider configuration not found.");
        }

        if (await EnsureProviderScopeAllowedAsync(provider.Configuration.StoreId, cancellationToken) is { } forbidden)
        {
            return forbidden;
        }

        // 2. Get the warehouse for origin address
        var warehouse = await warehouseService.GetWarehouseByIdAsync(request.WarehouseId, cancellationToken);
        if (warehouse == null)
        {
            return BadRequest("Warehouse not found.");
        }

        // 3. Build the shipping quote request
        var storeCurrencyCode = await GetStoreCurrencyCodeAsync(cancellationToken);
        var destinationAddress = new Core.Locality.Models.Address
        {
            AddressOne = "Test Street 1",
            TownCity = request.City,
            PostalCode = request.PostalCode,
            CountryCode = request.CountryCode,
            CountyState = !string.IsNullOrWhiteSpace(request.RegionCode)
                ? new Core.Locality.Models.CountyState { RegionCode = request.RegionCode }
                : new Core.Locality.Models.CountyState()
        };
        var quoteRequest = new ShippingQuoteRequest
        {
            CountryCode = request.CountryCode,
            RegionCode = request.RegionCode,
            PostalCode = request.PostalCode,
            City = request.City,
            DestinationAddress = destinationAddress,
            OriginWarehouseId = warehouse.Id,
            OriginAddress = warehouse.Address,
            ItemsSubtotal = request.ItemsSubtotal,
            CurrencyCode = storeCurrencyCode,
            IsEstimateMode = string.IsNullOrEmpty(request.PostalCode),
            Packages =
            [
                new ShipmentPackage(
                    request.WeightKg,
                    request.LengthCm,
                    request.WidthCm,
                    request.HeightCm)
            ],
            Items =
            [
                new ShippingQuoteItem
                {
                    Quantity = 1,
                    IsShippable = true,
                    TotalWeightKg = request.WeightKg,
                    LengthCm = request.LengthCm,
                    WidthCm = request.WidthCm,
                    HeightCm = request.HeightCm
                }
            ]
        };

        // 4. Get configured service types for this provider
        var configuredServiceTypes = await shippingOptionService.GetConfiguredServiceTypesAsync(
            provider.Metadata.Key,
            cancellationToken);
        var configuredSet = new HashSet<string>(configuredServiceTypes, StringComparer.OrdinalIgnoreCase);

        // 5. Get rates from the provider
        var response = new TestShippingProviderResultDto
        {
            ProviderKey = provider.Metadata.Key,
            ProviderName = provider.DisplayName
        };

        try
        {
            if (!provider.Provider.IsAvailableFor(quoteRequest))
            {
                response.IsSuccessful = false;
                response.Errors.Add("Provider is not available for this destination or configuration.");
                return Ok(response);
            }

            var quote = await provider.Provider.GetRatesAsync(quoteRequest, cancellationToken);

            if (quote == null)
            {
                response.IsSuccessful = false;
                response.Errors.Add("Provider returned no rates for this request.");
                return Ok(response);
            }

            // Track which configured service types were returned
            var returnedServiceTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            response.IsSuccessful = quote.Errors.Count == 0;
            response.ServiceLevels = quote.ServiceLevels.Select(sl =>
            {
                // Extract service type from extended properties (provider-specific key)
                var serviceType = ExtractServiceType(sl);
                if (!string.IsNullOrEmpty(serviceType))
                {
                    returnedServiceTypes.Add(serviceType);
                }

                return new TestShippingServiceLevelDto
                {
                    ServiceCode = sl.ServiceCode,
                    ServiceType = serviceType,
                    ServiceName = sl.ServiceName,
                    TotalCost = sl.TotalCost,
                    CurrencyCode = sl.CurrencyCode,
                    TransitTime = sl.TransitTime?.TotalDays > 0
                        ? $"{(int)Math.Ceiling(sl.TransitTime.Value.TotalDays)} day{((int)Math.Ceiling(sl.TransitTime.Value.TotalDays) != 1 ? "s" : "")}"
                        : null,
                    EstimatedDeliveryDate = sl.EstimatedDeliveryDate,
                    Description = sl.Description,
                    IsConfigured = !string.IsNullOrEmpty(serviceType) && configuredSet.Contains(serviceType),
                    IsValid = true
                };
            }).ToList();

            // Add configured service types that were NOT returned (invalid/unavailable)
            foreach (var configuredType in configuredServiceTypes)
            {
                if (!returnedServiceTypes.Contains(configuredType))
                {
                    response.ServiceLevels.Add(new TestShippingServiceLevelDto
                    {
                        ServiceCode = $"{provider.Metadata.Key}-{configuredType.ToLowerInvariant()}",
                        ServiceType = configuredType,
                        ServiceName = configuredType,
                        TotalCost = 0,
                        CurrencyCode = storeCurrencyCode ?? "USD",
                        IsConfigured = true,
                        IsValid = false
                    });
                }
            }

            response.Errors = quote.Errors.ToList();
        }
        catch (Exception ex)
        {
            response.IsSuccessful = false;
            response.Errors.Add($"Error testing provider: {ex.Message}");
        }

        return Ok(response);
    }

    /// <summary>
    /// Extract service type code from a shipping service level.
    /// Uses the concrete ServiceType property instead of magic strings in ExtendedProperties.
    /// </summary>
    private static string? ExtractServiceType(ShippingServiceLevel sl)
    {
        return sl.ServiceType?.Code;
    }

    // ============================================
    // Mapping Helpers
    // ============================================

    private static ShippingProviderDto MapToProviderDto(RegisteredShippingProvider registered)
    {
        var meta = registered.Metadata;
        var iconSvg = meta.IconSvg ?? ProviderBrandLogoCatalog.GetShippingProviderIconSvg(meta.Key);
        return new ShippingProviderDto
        {
            Key = meta.Key,
            DisplayName = registered.DisplayName,
            Icon = meta.Icon,
            IconSvg = iconSvg,
            Description = meta.Description,
            SupportsRealTimeRates = meta.SupportsRealTimeRates,
            SupportsTracking = meta.SupportsTracking,
            SupportsLabelGeneration = meta.SupportsLabelGeneration,
            SupportsDeliveryDateSelection = meta.SupportsDeliveryDateSelection,
            SupportsInternational = meta.SupportsInternational,
            RequiresFullAddress = meta.RequiresFullAddress,
            IsEnabled = registered.IsEnabled,
            ConfigurationId = registered.Configuration?.Id,
            SetupInstructions = meta.SetupInstructions,
            ConfigCapabilities = new ProviderConfigCapabilitiesDto
            {
                HasLocationBasedCosts = meta.ConfigCapabilities.HasLocationBasedCosts,
                HasWeightTiers = meta.ConfigCapabilities.HasWeightTiers,
                UsesLiveRates = meta.ConfigCapabilities.UsesLiveRates,
                RequiresGlobalConfig = meta.ConfigCapabilities.RequiresGlobalConfig
            }
        };
    }

    private async Task<ShippingProviderConfigurationDto> MapToConfigurationDtoAsync(
        ShippingProviderConfiguration configuration,
        RegisteredShippingProvider? provider,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string>? config = null;
        if (!string.IsNullOrEmpty(configuration.SettingsJson))
        {
            var parsed = ProviderSettingsMaskingHelper.ParseSettingsAsStrings(configuration.SettingsJson);
            if (provider != null)
            {
                var fields = await provider.Provider.GetConfigurationFieldsAsync(cancellationToken);
                var sensitiveKeys = ProviderSettingsMaskingHelper.GetSensitiveKeys(fields);
                config = ProviderSettingsMaskingHelper.MaskSensitiveValues(parsed, sensitiveKeys);
            }
            else
            {
                config = parsed;
            }
        }

        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var isStoreOverride = targetStoreId.HasValue && configuration.StoreId == targetStoreId.Value;
        var inheritsGlobal = targetStoreId.HasValue && !configuration.StoreId.HasValue;

        return new ShippingProviderConfigurationDto
        {
            Id = configuration.Id,
            ProviderKey = configuration.ProviderKey,
            DisplayName = configuration.DisplayName ?? provider?.Metadata.DisplayName ?? configuration.ProviderKey,
            IsEnabled = configuration.IsEnabled,
            IsStoreOverride = isStoreOverride,
            InheritsGlobal = inheritsGlobal,
            Configuration = config,
            SortOrder = configuration.SortOrder,
            DateCreated = configuration.CreateDate,
            DateUpdated = configuration.UpdateDate,
            Provider = provider != null ? MapToProviderDto(provider) : null
        };
    }

    private static ProviderConfigurationFieldDto MapToFieldDto(ProviderConfigurationField field)
    {
        return new ProviderConfigurationFieldDto
        {
            Key = field.Key,
            Label = field.Label,
            Description = field.Description,
            FieldType = field.FieldType.ToString(),
            IsRequired = field.IsRequired,
            IsSensitive = field.IsSensitive,
            DefaultValue = field.DefaultValue,
            Placeholder = field.Placeholder,
            Options = field.Options?.Select(o => new SelectOption
            {
                Value = o.Value,
                Label = o.Label
            }).ToList()
        };
    }
}
