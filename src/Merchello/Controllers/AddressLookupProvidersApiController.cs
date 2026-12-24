using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.AddressLookup.Dtos;
using Merchello.Core.AddressLookup.Providers;
using Merchello.Core.AddressLookup.Providers.BuiltIn;
using Merchello.Core.AddressLookup.Providers.Interfaces;
using Merchello.Core.AddressLookup.Providers.Models;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Dtos;
using Merchello.Core.Shared.Providers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.Controllers;

/// <summary>
/// API controller for managing address lookup providers in the backoffice.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class AddressLookupProvidersApiController(
    IAddressLookupProviderManager providerManager,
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
    /// Get all available address lookup providers.
    /// </summary>
    [HttpGet("address-lookup-providers")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<List<AddressLookupProviderDto>>(StatusCodes.Status200OK)]
    public async Task<List<AddressLookupProviderDto>> GetProviders(CancellationToken cancellationToken = default)
    {
        var providers = await providerManager.GetProvidersAsync(cancellationToken);
        var dtos = new List<AddressLookupProviderDto>(providers.Count);
        foreach (var provider in providers)
        {
            dtos.Add(await MapToProviderDtoAsync(provider, cancellationToken));
        }

        return dtos;
    }

    /// <summary>
    /// Get the currently active address lookup provider.
    /// </summary>
    [HttpGet("address-lookup-providers/active")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<AddressLookupProviderDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetActiveProvider(CancellationToken cancellationToken = default)
    {
        var provider = await providerManager.GetActiveProviderAsync(cancellationToken);
        if (provider == null)
        {
            return NotFound("No active address lookup provider found.");
        }

        return Ok(await MapToProviderDtoAsync(provider, cancellationToken));
    }

    /// <summary>
    /// Get configuration fields for an address lookup provider.
    /// </summary>
    [HttpGet("address-lookup-providers/{alias}/fields")]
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
    /// Activate an address lookup provider (only one can be active at a time).
    /// </summary>
    [HttpPut("address-lookup-providers/{alias}/activate")]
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

        if (provider.Metadata.RequiresApiCredentials)
        {
            var fields = (await provider.Provider.GetConfigurationFieldsAsync(cancellationToken))?.ToList() ?? [];
            var view = ProviderConfigurationView.Create(
                provider.Setting,
                ProviderSettingsMaskingHelper.ParseSettingsAsStrings(provider.Setting?.SettingsJson),
                fields,
                storeContext);

            if (!AreRequiredFieldsConfigured(provider.Metadata, fields, view.FilledInKeys))
            {
                return BadRequest("Configure required credentials before activating this provider.");
            }
        }

        var success = await providerManager.SetActiveProviderAsync(alias, cancellationToken);
        if (!success)
        {
            return BadRequest("Failed to activate provider.");
        }

        return Ok(new { message = $"Address lookup provider '{provider.Metadata.DisplayName}' is now active." });
    }

    /// <summary>
    /// Deactivate all address lookup providers.
    /// </summary>
    [HttpPut("address-lookup-providers/deactivate")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> DeactivateProviders(CancellationToken cancellationToken = default)
    {
        if (await EnsureGlobalMutationAllowedAsync(cancellationToken) is { } forbidden)
        {
            return forbidden;
        }

        var success = await providerManager.DeactivateAllProvidersAsync(cancellationToken);
        if (!success)
        {
            return BadRequest("Failed to deactivate providers.");
        }

        return Ok(new { message = "Address lookup providers disabled." });
    }

    /// <summary>
    /// Save address lookup provider configuration settings.
    /// </summary>
    [HttpPut("address-lookup-providers/{alias}/settings")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SaveProviderSettings(
        string alias,
        [FromBody] SaveAddressLookupProviderSettingsDto request,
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

        var change = ProviderConfigurationChange.Resolve(new ProviderConfigurationChangeRequest
        {
            Submitted = request.Configuration,
            UseGlobalConfiguration = request.UseGlobalConfiguration ?? false,
            Setting = provider.Setting,
            Stored = ProviderSettingsMaskingHelper.ParseSettingsAsStrings(provider.Setting?.SettingsJson),
            Fields = (await provider.Provider.GetConfigurationFieldsAsync(cancellationToken))?.ToList() ?? [],
            StoreContext = storeContext
        });
        if (change.Error != null || change.KeepsStored)
        {
            return BadRequest(change.Error ?? "No settings were sent, so nothing was saved.");
        }

        if (change.UsesGlobal)
        {
            if (!await providerManager.UseGlobalSettingsAsync(alias, cancellationToken))
            {
                return BadRequest("Failed to save provider settings.");
            }

            return Ok(new { message = "This store now uses the global settings." });
        }

        var mergedConfiguration = change.Values;

        if (string.Equals(provider.Metadata.Alias, "google-places", StringComparison.OrdinalIgnoreCase) &&
            mergedConfiguration.TryGetValue("allowedCountries", out var rawAllowedCountries))
        {
            if (!GooglePlacesAddressLookupProvider.TryValidateAllowedCountries(
                    rawAllowedCountries,
                    out var normalizedAllowedCountries,
                    out var countryError))
            {
                return BadRequest(countryError);
            }

            if (normalizedAllowedCountries != null)
            {
                mergedConfiguration["allowedCountries"] = normalizedAllowedCountries;
            }
            else
            {
                mergedConfiguration.Remove("allowedCountries");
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
    /// Test/validate an address lookup provider's configuration.
    /// </summary>
    [HttpPost("address-lookup-providers/{alias}/test")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<TestAddressLookupProviderResultDto>(StatusCodes.Status200OK)]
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

        if (await EnsureProviderScopeAllowedAsync(provider.Setting?.CredentialsStoreId, cancellationToken) is { } forbidden)
        {
            return forbidden;
        }

        var response = new TestAddressLookupProviderResultDto();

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

    private async Task<AddressLookupProviderDto> MapToProviderDtoAsync(
        RegisteredAddressLookupProvider registered,
        CancellationToken cancellationToken)
    {
        var meta = registered.Metadata;
        var fields = (await registered.Provider.GetConfigurationFieldsAsync(cancellationToken))?.ToList() ?? [];
        var view = ProviderConfigurationView.Create(
            registered.Setting,
            ProviderSettingsMaskingHelper.ParseSettingsAsStrings(registered.Setting?.SettingsJson),
            fields,
            storeContext);

        return new AddressLookupProviderDto
        {
            Alias = meta.Alias,
            DisplayName = meta.DisplayName,
            Icon = meta.Icon,
            IconSvg = meta.IconSvg,
            Description = meta.Description,
            RequiresApiCredentials = meta.RequiresApiCredentials,
            SetupInstructions = meta.SetupInstructions,
            SupportedCountries = meta.SupportedCountries?.ToArray(),
            IsActive = registered.IsActive,
            IsStoreOverride = view.IsStoreOverride,
            InheritsGlobal = view.InheritsGlobal,
            UsesGlobalConfiguration = view.UsesGlobalConfiguration,
            HasUnreadableConfiguration = view.HasUnreadableConfiguration,
            NeedsSettingsChoice = view.NeedsSettingsChoice,
            HasGlobalConfiguration = view.HasGlobalConfiguration,
            GlobalConfigurationKeys = view.GlobalConfigurationKeys,
            MissingConfigurationFields = view.MissingConfigurationFields,
            IsConfigured = AreRequiredFieldsConfigured(meta, fields, view.FilledInKeys),
            Configuration = view.Configuration
        };
    }

    private static bool AreRequiredFieldsConfigured(
        AddressLookupProviderMetadata meta,
        IReadOnlyList<ProviderConfigurationField> fields,
        IReadOnlySet<string> filledInKeys)
    {
        var requiredFields = fields.Where(f => f.IsRequired && !string.IsNullOrWhiteSpace(f.Key)).ToList();
        if (requiredFields.Count > 0)
        {
            return requiredFields.All(f => filledInKeys.Contains(f.Key));
        }

        if (meta.RequiresApiCredentials)
        {
            return filledInKeys.Count > 0;
        }

        return true;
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
