using System.Globalization;
using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Dtos;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Tax.Dtos;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.Controllers;

/// <summary>
/// API controller for managing tax providers in the backoffice.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class TaxProvidersApiController(
    ITaxProviderManager providerManager,
    IStoreContext? storeContext = null,
    IMerchelloPermissionEvaluator? permissionEvaluator = null,
    IBackOfficeSecurityAccessor? backOfficeSecurityAccessor = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IAuthorizationHelper? authorizationHelper = null) : MerchelloApiControllerBase
{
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
    /// Get all available tax providers.
    /// </summary>
    [HttpGet("tax-providers")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<List<TaxProviderDto>>(StatusCodes.Status200OK)]
    public async Task<List<TaxProviderDto>> GetProviders(CancellationToken cancellationToken = default)
    {
        var providers = await providerManager.GetProvidersAsync(cancellationToken);
        var dtos = new List<TaxProviderDto>(providers.Count);
        foreach (var provider in providers)
        {
            dtos.Add(await MapToProviderDtoAsync(provider, cancellationToken));
        }

        return dtos;
    }

    /// <summary>
    /// Get the currently active tax provider.
    /// </summary>
    [HttpGet("tax-providers/active")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<TaxProviderDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetActiveProvider(CancellationToken cancellationToken = default)
    {
        var provider = await providerManager.GetActiveProviderAsync(cancellationToken);
        if (provider == null)
        {
            return NotFound("No active tax provider found.");
        }

        return Ok(await MapToProviderDtoAsync(provider, cancellationToken));
    }

    /// <summary>
    /// Get configuration fields for a tax provider.
    /// </summary>
    [HttpGet("tax-providers/{alias}/fields")]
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
    /// Activate a tax provider (only one can be active at a time).
    /// </summary>
    [HttpPut("tax-providers/{alias}/activate")]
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

        return Ok(new { message = $"Tax provider '{provider.Metadata.DisplayName}' is now active." });
    }

    /// <summary>
    /// Save tax provider configuration settings.
    /// </summary>
    [HttpPut("tax-providers/{alias}/settings")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SaveProviderSettings(
        string alias,
        [FromBody] SaveTaxProviderSettingsDto request,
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

        var existingConfiguration = provider.Configuration?.GetAll();
        var fields = (await provider.Provider.GetConfigurationFieldsAsync(cancellationToken)).ToList();
        var filteredSubmitted = ProviderSettingsMaskingHelper.FilterToDeclaredKeys(request.Configuration, fields);
        var sensitiveKeys = ProviderSettingsMaskingHelper.GetSensitiveKeys(fields);

        var crossingGlobalToStore = ProviderSettingsMaskingHelper.IsCrossingGlobalToStoreOverride(
            provider.Setting?.StoreId,
            storeContext);
        var targetChanged = ProviderSettingsMaskingHelper.HasConnectionTargetChanged(
            filteredSubmitted,
            existingConfiguration,
            fields);

        if (crossingGlobalToStore &&
            (ProviderSettingsMaskingHelper.HasMaskedSensitiveValues(filteredSubmitted, sensitiveKeys) ||
             ProviderSettingsMaskingHelper.HasStoredSensitiveValuesNotReentered(filteredSubmitted, existingConfiguration, sensitiveKeys)))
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
             ProviderSettingsMaskingHelper.HasStoredSensitiveValuesNotReentered(filteredSubmitted, existingConfiguration, sensitiveKeys)))
        {
            return BadRequest("Credentials must be re-entered when changing the provider target host or endpoint URL.");
        }

        var mergedConfiguration = ProviderSettingsMaskingHelper.MergeWithExistingSecrets(
            filteredSubmitted,
            (crossingGlobalToStore || targetChanged) ? null : existingConfiguration,
            sensitiveKeys);

        if (string.Equals(provider.Metadata.Alias, "avalara", StringComparison.OrdinalIgnoreCase) &&
            mergedConfiguration.TryGetValue("accountId", out var accountIdRaw) &&
            !string.IsNullOrWhiteSpace(accountIdRaw) &&
            (!int.TryParse(accountIdRaw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedAccountId) || parsedAccountId <= 0))
        {
            return BadRequest("Avalara Account ID must be a positive numeric value.");
        }

        if (string.Equals(provider.Metadata.Alias, "stripe-tax", StringComparison.OrdinalIgnoreCase) &&
            mergedConfiguration.TryGetValue("apiKey", out var stripeApiKey) &&
            !string.IsNullOrWhiteSpace(stripeApiKey) &&
            stripeApiKey.Trim().StartsWith("pk_", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest("Stripe Tax requires a Secret API Key (sk_test_... / sk_live_...) or Restricted Key (rk_...), not a publishable key.");
        }

        if (string.Equals(provider.Metadata.Alias, "taxjar", StringComparison.OrdinalIgnoreCase) &&
            mergedConfiguration.TryGetValue("fromCountry", out var fromCountryRaw) &&
            !string.IsNullOrWhiteSpace(fromCountryRaw))
        {
            var trimmedCountry = fromCountryRaw.Trim();
            if (trimmedCountry.Length != 2 || !trimmedCountry.All(char.IsLetter))
            {
                return BadRequest("TaxJar Origin Country (fromCountry) must be a two-letter ISO country code (e.g., US).");
            }
        }

        var success = await providerManager.SaveProviderSettingsAsync(alias, mergedConfiguration, cancellationToken);
        if (!success)
        {
            return BadRequest("Failed to save provider settings.");
        }

        return Ok(new { message = "Settings saved successfully." });
    }

    /// <summary>
    /// Test/validate a tax provider's configuration.
    /// </summary>
    [HttpPost("tax-providers/{alias}/test")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<TestTaxProviderResultDto>(StatusCodes.Status200OK)]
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

        var response = new TestTaxProviderResultDto();

        try
        {
            var result = await provider.Provider.ValidateConfigurationAsync(cancellationToken);
            response.IsSuccessful = result.IsValid;
            response.ErrorMessage = result.ErrorMessage;
            response.Details = result.Details;
        }
        catch (Exception ex)
        {
            response.IsSuccessful = false;
            response.ErrorMessage = ex.Message;
        }

        return Ok(response);
    }

    private async Task<TaxProviderDto> MapToProviderDtoAsync(
        RegisteredTaxProvider registered,
        CancellationToken cancellationToken)
    {
        var meta = registered.Metadata;
        var iconSvg = meta.IconSvg ?? ProviderBrandLogoCatalog.GetTaxProviderIconSvg(meta.Alias);
        Dictionary<string, string>? config = null;

        var configurationValues = registered.Configuration?.GetAll();
        if (configurationValues is { Count: > 0 })
        {
            var fields = await registered.Provider.GetConfigurationFieldsAsync(cancellationToken);
            var sensitiveKeys = ProviderSettingsMaskingHelper.GetSensitiveKeys(fields);
            config = ProviderSettingsMaskingHelper.MaskSensitiveValues(configurationValues, sensitiveKeys);
        }

        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var isStoreOverride = targetStoreId.HasValue && registered.Setting?.StoreId == targetStoreId.Value;
        var inheritsGlobal = targetStoreId.HasValue && registered.Setting != null && !registered.Setting.StoreId.HasValue;

        return new TaxProviderDto
        {
            Alias = meta.Alias,
            DisplayName = meta.DisplayName,
            Icon = meta.Icon,
            IconSvg = iconSvg,
            Description = meta.Description,
            SupportsRealTimeCalculation = meta.SupportsRealTimeCalculation,
            RequiresApiCredentials = meta.RequiresApiCredentials,
            SetupInstructions = meta.SetupInstructions,
            IsActive = registered.IsActive,
            IsStoreOverride = isStoreOverride,
            InheritsGlobal = inheritsGlobal,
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
