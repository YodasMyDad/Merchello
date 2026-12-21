using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Reviews.Providers.Models;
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
/// Backoffice API controller for managing pluggable review providers (Global Defaults &amp; Store Overrides).
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class ReviewProvidersApiController(
    IReviewProviderManager providerManager,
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
    [HttpGet("review-providers")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<List<ReviewProviderDto>>(StatusCodes.Status200OK)]
    public async Task<List<ReviewProviderDto>> GetProviders(CancellationToken cancellationToken = default)
    {
        var providers = await providerManager.GetProvidersAsync(cancellationToken);
        var active = await providerManager.GetActiveProviderAsync(cancellationToken);
        var activeAlias = active?.Metadata.Alias;

        var dtos = new List<ReviewProviderDto>(providers.Count);
        foreach (var provider in providers)
        {
            var isEffectiveActive = string.Equals(provider.Metadata.Alias, activeAlias, StringComparison.OrdinalIgnoreCase);
            dtos.Add(await MapToProviderDtoAsync(provider, isEffectiveActive, cancellationToken));
        }

        return dtos;
    }

    [HttpGet("review-providers/active")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<ReviewProviderDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetActiveProvider(CancellationToken cancellationToken = default)
    {
        var provider = await providerManager.GetActiveProviderAsync(cancellationToken);
        if (provider == null)
        {
            return NotFound("No active review provider found.");
        }

        return Ok(await MapToProviderDtoAsync(provider, isEffectiveActive: true, cancellationToken));
    }

    [HttpGet("review-providers/{alias}/fields")]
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
        return Ok(fields.Select(MapToFieldDto).ToList());
    }

    [HttpPut("review-providers/{alias}/activate")]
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
            return BadRequest("Failed to activate review provider.");
        }

        return Ok(new { message = $"Review provider '{provider.Metadata.DisplayName}' is now active." });
    }

    [HttpPut("review-providers/{alias}/settings")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SaveProviderSettings(
        string alias,
        [FromBody] SaveReviewProviderSettingsDto request,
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

        var success = await providerManager.SaveProviderSettingsAsync(alias, mergedConfiguration, cancellationToken);
        if (!success)
        {
            return BadRequest("Failed to save review provider settings.");
        }

        return Ok(new { message = "Settings saved successfully." });
    }

    [HttpPost("review-providers/{alias}/test")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<TestReviewProviderResultDto>(StatusCodes.Status200OK)]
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

        var response = new TestReviewProviderResultDto();
        try
        {
            var result = await provider.Provider.TestConnectionAsync(cancellationToken);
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

    private async Task<ReviewProviderDto> MapToProviderDtoAsync(
        RegisteredReviewProvider registered,
        bool isEffectiveActive,
        CancellationToken cancellationToken)
    {
        var meta = registered.Metadata;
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

        return new ReviewProviderDto
        {
            Alias = meta.Alias,
            DisplayName = meta.DisplayName,
            Icon = meta.Icon,
            IconSvg = meta.IconSvg,
            Description = meta.Description,
            SupportsNativeReviews = meta.SupportsNativeReviews,
            SupportsProductReviews = meta.SupportsProductReviews,
            SupportsStoreReviews = meta.SupportsStoreReviews,
            SupportsInvitations = meta.SupportsInvitations,
            SupportsPhotoUploads = meta.SupportsPhotoUploads,
            SetupInstructions = meta.SetupInstructions,
            IsActive = isEffectiveActive,
            IsConfigured = registered.IsConfigured || meta.SupportsNativeReviews,
            IsStoreOverride = isStoreOverride,
            InheritsGlobal = inheritsGlobal,
            Configuration = config
        };
    }

    private static ProviderConfigurationFieldDto MapToFieldDto(ProviderConfigurationField field) =>
        new()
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
