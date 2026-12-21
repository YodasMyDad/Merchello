using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.ExchangeRates.Dtos;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Dtos;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.Controllers;

/// <summary>
/// API controller for managing exchange rate providers in the backoffice
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class ExchangeRateProvidersApiController(
    IExchangeRateProviderManager providerManager,
    IExchangeRateCache exchangeRateCache,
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

    /// <summary>
    /// Get all available exchange rate providers discovered from assemblies
    /// </summary>
    [HttpGet("exchange-rate-providers/available")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<List<ExchangeRateProviderDto>>(StatusCodes.Status200OK)]
    public async Task<List<ExchangeRateProviderDto>> GetAvailableProviders(CancellationToken cancellationToken = default)
    {
        var providers = await providerManager.GetProvidersAsync(cancellationToken);
        var dtos = new List<ExchangeRateProviderDto>(providers.Count);
        foreach (var provider in providers)
        {
            dtos.Add(await MapToProviderDtoAsync(provider, cancellationToken));
        }

        return dtos;
    }

    /// <summary>
    /// Get all exchange rate providers with their settings
    /// </summary>
    [HttpGet("exchange-rate-providers")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<List<ExchangeRateProviderDto>>(StatusCodes.Status200OK)]
    public async Task<List<ExchangeRateProviderDto>> GetProviders(CancellationToken cancellationToken = default)
    {
        var providers = await providerManager.GetProvidersAsync(cancellationToken);
        var dtos = new List<ExchangeRateProviderDto>(providers.Count);
        foreach (var provider in providers)
        {
            dtos.Add(await MapToProviderDtoAsync(provider, cancellationToken));
        }

        return dtos;
    }

    /// <summary>
    /// Get configuration fields for an exchange rate provider
    /// </summary>
    [HttpGet("exchange-rate-providers/{alias}/fields")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<List<ProviderConfigurationFieldDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetProviderFields(string alias, CancellationToken cancellationToken = default)
    {
        var providers = await providerManager.GetProvidersAsync(cancellationToken);
        var provider = providers.FirstOrDefault(p =>
            string.Equals(p.Metadata.Alias, alias, StringComparison.OrdinalIgnoreCase));

        if (provider == null)
        {
            return NotFound($"Provider '{alias}' not found.");
        }

        var fields = await provider.Provider.GetConfigurationFieldsAsync(cancellationToken);
        var result = fields.Select(MapToFieldDto).ToList();

        return Ok(result);
    }

    /// <summary>
    /// Activate an exchange rate provider (only one can be active at a time)
    /// </summary>
    [HttpPut("exchange-rate-providers/{alias}/activate")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ActivateProvider(string alias, CancellationToken cancellationToken = default)
    {
        if (await EnsureGlobalMutationAllowedAsync(cancellationToken) is { } forbidden)
        {
            return forbidden;
        }

        var providers = await providerManager.GetProvidersAsync(cancellationToken);
        var provider = providers.FirstOrDefault(p =>
            string.Equals(p.Metadata.Alias, alias, StringComparison.OrdinalIgnoreCase));

        if (provider == null)
        {
            return NotFound($"Provider '{alias}' not found.");
        }

        var success = await providerManager.SetActiveProviderAsync(alias, cancellationToken);
        if (!success)
        {
            return BadRequest("Failed to activate provider.");
        }

        // Invalidate cache so new provider's rates will be fetched
        await exchangeRateCache.InvalidateAsync(cancellationToken);

        return Ok(new { message = $"Provider '{provider.Metadata.DisplayName}' is now active." });
    }

    /// <summary>
    /// Save exchange rate provider configuration settings
    /// </summary>
    [HttpPut("exchange-rate-providers/{alias}/settings")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SaveProviderSettings(
        string alias,
        [FromBody] SaveExchangeRateProviderSettingsDto request,
        CancellationToken cancellationToken = default)
    {
        if (await EnsureGlobalMutationAllowedAsync(cancellationToken) is { } forbidden)
        {
            return forbidden;
        }

        var providers = await providerManager.GetProvidersAsync(cancellationToken);
        var provider = providers.FirstOrDefault(p =>
            string.Equals(p.Metadata.Alias, alias, StringComparison.OrdinalIgnoreCase));

        if (provider == null)
        {
            return NotFound($"Provider '{alias}' not found.");
        }

        var fields = (await provider.Provider.GetConfigurationFieldsAsync(cancellationToken)).ToList();
        var filteredSubmitted = ProviderSettingsMaskingHelper.FilterToDeclaredKeys(request.Configuration, fields);
        var sensitiveKeys = ProviderSettingsMaskingHelper.GetSensitiveKeys(fields);
        var existingValues = ProviderSettingsMaskingHelper.ParseSettingsAsStrings(provider.Setting?.SettingsJson);

        var crossingGlobalToStore = ProviderSettingsMaskingHelper.IsCrossingGlobalToStoreOverride(
            provider.Setting?.StoreId,
            storeContext);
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

        if (crossingGlobalToStore)
        {
            var missingRequiredSensitive = fields
                .Where(f => f.IsRequired && f.IsSensitive && !string.IsNullOrWhiteSpace(f.Key))
                .Where(f => !filteredSubmitted.TryGetValue(f.Key, out var submittedVal) ||
                            string.IsNullOrWhiteSpace(submittedVal) ||
                            ProviderSettingsMaskingHelper.IsMaskedValue(submittedVal))
                .Select(f => f.Label)
                .ToList();

            if (missingRequiredSensitive.Count > 0)
            {
                return BadRequest(
                    $"Cannot create a store override without entering store-specific credentials. Required field(s) missing: {string.Join(", ", missingRequiredSensitive)}.");
            }
        }

        if (targetChanged &&
            (ProviderSettingsMaskingHelper.HasMaskedSensitiveValues(filteredSubmitted, sensitiveKeys) ||
             ProviderSettingsMaskingHelper.HasStoredSensitiveValuesNotReentered(filteredSubmitted, existingValues, sensitiveKeys)))
        {
            return BadRequest("Credentials must be re-entered when changing the provider target host or endpoint URL.");
        }

        var mergedConfiguration = ProviderSettingsMaskingHelper.MergeWithExistingSecrets(
            filteredSubmitted,
            (crossingGlobalToStore || targetChanged) ? null : existingValues,
            sensitiveKeys);

        if (string.Equals(provider.Metadata.Alias, "frankfurter", StringComparison.OrdinalIgnoreCase) &&
            mergedConfiguration.TryGetValue(FrankfurterExchangeRateProvider.BaseUrlKey, out var baseUrlRaw))
        {
            mergedConfiguration.Remove(FrankfurterExchangeRateProvider.BaseUrlKey);
            if (!string.IsNullOrWhiteSpace(baseUrlRaw))
            {
                if (!FrankfurterExchangeRateProvider.TryValidateBaseUrl(
                        baseUrlRaw,
                        out var normalizedBaseUrl,
                        out var baseUrlError))
                {
                    return BadRequest(baseUrlError);
                }

                mergedConfiguration[FrankfurterExchangeRateProvider.BaseUrlKey] = normalizedBaseUrl;
            }
        }

        var success = await providerManager.SaveProviderSettingsAsync(alias, mergedConfiguration, cancellationToken);
        if (!success)
        {
            return BadRequest("Failed to save provider settings.");
        }

        // Invalidate cache so provider will be reconfigured
        await exchangeRateCache.InvalidateAsync(cancellationToken);

        return Ok(new { message = "Settings saved successfully." });
    }

    /// <summary>
    /// Test an exchange rate provider by fetching rates
    /// </summary>
    [HttpPost("exchange-rate-providers/{alias}/test")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<TestExchangeRateProviderResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> TestProvider(string alias, CancellationToken cancellationToken = default)
    {
        var providers = await providerManager.GetProvidersAsync(cancellationToken);
        var provider = providers.FirstOrDefault(p =>
            string.Equals(p.Metadata.Alias, alias, StringComparison.OrdinalIgnoreCase));

        if (provider == null)
        {
            return NotFound($"Provider '{alias}' not found.");
        }

        if (await EnsureProviderScopeAllowedAsync(provider.Setting?.StoreId, cancellationToken) is { } forbidden)
        {
            return forbidden;
        }

        var runtimeCurrency = storeSettingsService != null
            ? (await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello.StoreCurrencyCode
            : null;
        var baseCurrency = !string.IsNullOrWhiteSpace(runtimeCurrency)
            ? runtimeCurrency
            : _settings.StoreCurrencyCode;
        var response = new TestExchangeRateProviderResultDto
        {
            BaseCurrency = baseCurrency
        };

        try
        {
            var result = await provider.Provider.GetRatesAsync(baseCurrency, cancellationToken);

            response.IsSuccessful = result.Success;
            response.ErrorMessage = result.ErrorMessage;
            response.RateTimestamp = result.TimestampUtc;
            response.TotalRatesCount = result.Rates.Count;

            if (result.Success && result.Rates.Count > 0)
            {
                // Return a sample of common currencies
                var commonCurrencies = new[] { "USD", "EUR", "GBP", "JPY", "CAD", "AUD", "CHF", "CNY", "INR", "MXN", "BRL" };
                response.SampleRates = result.Rates
                    .Where(r => commonCurrencies.Contains(r.Key, StringComparer.OrdinalIgnoreCase))
                    .OrderBy(r => Array.IndexOf(commonCurrencies, r.Key.ToUpperInvariant()))
                    .Take(10)
                    .ToDictionary(r => r.Key, r => r.Value);

                // If no common currencies found, just take first 10
                if (response.SampleRates.Count == 0)
                {
                    response.SampleRates = result.Rates
                        .Take(10)
                        .ToDictionary(r => r.Key, r => r.Value);
                }
            }
        }
        catch (Exception ex)
        {
            response.IsSuccessful = false;
            response.ErrorMessage = ex.Message;
        }

        return Ok(response);
    }

    /// <summary>
    /// Force refresh the exchange rate cache
    /// </summary>
    [HttpPost("exchange-rate-providers/refresh")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> RefreshRates(CancellationToken cancellationToken = default)
    {
        var activeProvider = await providerManager.GetActiveProviderAsync(cancellationToken);
        if (activeProvider != null &&
            await EnsureProviderScopeAllowedAsync(activeProvider.Setting?.StoreId, cancellationToken) is { } forbidden)
        {
            return forbidden;
        }

        var success = await exchangeRateCache.RefreshAsync(cancellationToken);
        if (!success)
        {
            return StatusCode(StatusCodes.Status500InternalServerError, new { message = "Failed to refresh exchange rates." });
        }

        return Ok(new { message = "Exchange rates refreshed successfully." });
    }

    /// <summary>
    /// Get the current exchange rate snapshot from cache
    /// </summary>
    [HttpGet("exchange-rate-providers/snapshot")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<ExchangeRateSnapshotDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSnapshot(CancellationToken cancellationToken = default)
    {
        var snapshot = await exchangeRateCache.GetSnapshotAsync(cancellationToken);
        if (snapshot == null)
        {
            return NotFound("No exchange rate snapshot available.");
        }

        // Get the active provider's setting for LastFetchedAt
        var activeProvider = await providerManager.GetActiveProviderAsync(cancellationToken);

        var dto = new ExchangeRateSnapshotDto
        {
            ProviderAlias = snapshot.ProviderAlias,
            BaseCurrency = snapshot.BaseCurrency,
            Rates = snapshot.Rates,
            TimestampUtc = snapshot.TimestampUtc,
            LastFetchedAt = activeProvider?.Setting?.LastFetchedAt
        };

        return Ok(dto);
    }

    // ============================================
    // Mapping Helpers
    // ============================================

    private async Task<ExchangeRateProviderDto> MapToProviderDtoAsync(
        RegisteredExchangeRateProvider registered,
        CancellationToken cancellationToken)
    {
        var meta = registered.Metadata;
        Dictionary<string, string>? config = null;

        if (registered.Setting != null && !string.IsNullOrEmpty(registered.Setting.SettingsJson))
        {
            var parsed = ProviderSettingsMaskingHelper.ParseSettingsAsStrings(registered.Setting.SettingsJson);
            var fields = await registered.Provider.GetConfigurationFieldsAsync(cancellationToken);
            var sensitiveKeys = ProviderSettingsMaskingHelper.GetSensitiveKeys(fields);
            config = ProviderSettingsMaskingHelper.MaskSensitiveValues(parsed, sensitiveKeys);
        }

        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var isStoreOverride = targetStoreId.HasValue && registered.Setting?.StoreId == targetStoreId.Value;
        var inheritsGlobal = targetStoreId.HasValue && registered.Setting != null && !registered.Setting.StoreId.HasValue;

        return new ExchangeRateProviderDto
        {
            Alias = meta.Alias,
            DisplayName = meta.DisplayName,
            Icon = meta.Icon,
            Description = meta.Description,
            SupportsHistoricalRates = meta.SupportsHistoricalRates,
            SupportedCurrencies = meta.SupportedCurrencies,
            IsActive = registered.IsActive,
            IsStoreOverride = isStoreOverride,
            InheritsGlobal = inheritsGlobal,
            LastFetchedAt = registered.Setting?.LastFetchedAt,
            Configuration = config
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
