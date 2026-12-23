using System.Text.Json;
using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Dtos;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;
using Umbraco.Cms.Core.Services;

namespace Merchello.Controllers;

/// <summary>
/// API controller for managing payment providers in the backoffice
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class PaymentProvidersApiController(
    IPaymentProviderManager providerManager,
    IOptions<MerchelloSettings> merchelloSettings,
    IMediaService mediaService,
    MediaUrlGeneratorCollection mediaUrlGenerators,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ICurrencyService? currencyService = null,
    ILogger<PaymentProvidersApiController>? logger = null,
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

    private async Task<IActionResult?> EnsureTestModeAndScopeAllowedAsync(
        PaymentProviderSetting setting,
        CancellationToken cancellationToken)
    {
        if (GlobalResourceAuthorizationHelper.RequiresGlobalProviderAuthorization(setting.StoreId, storeContext))
        {
            var canMutateGlobal = await GlobalResourceAuthorizationHelper.CanMutateGlobalResourceAsync(
                permissionEvaluator,
                backOfficeSecurityAccessor,
                multiStoreService,
                authorizationHelper,
                User,
                cancellationToken);
            if (!canMutateGlobal)
            {
                return Forbid();
            }
        }

        if (setting.IsTestMode)
        {
            return null;
        }

        return BadRequest(new
        {
            errorCode = "live_mode_blocked",
            message = $"Payment provider '{setting.ProviderAlias}' is in Live mode. Switch the provider to Test mode before executing test actions."
        });
    }

    private static bool TryValidateSafeExternalHttpUrl(string? url, out string? safeUrl)
    {
        safeUrl = null;
        if (string.IsNullOrWhiteSpace(url))
        {
            return true;
        }

        var trimmed = url.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            safeUrl = trimmed;
            return true;
        }

        return false;
    }

    private static bool TryValidateSafeScriptUrl(string? url, bool allowAppPluginsRelative, out string? safeUrl)
    {
        safeUrl = null;
        if (string.IsNullOrWhiteSpace(url))
        {
            return true;
        }

        var trimmed = url.Trim();
        if (allowAppPluginsRelative &&
            trimmed.StartsWith("/App_Plugins/", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("//", StringComparison.Ordinal) &&
            !trimmed.Contains("..", StringComparison.Ordinal) &&
            !trimmed.Contains('\\', StringComparison.Ordinal))
        {
            safeUrl = trimmed;
            return true;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
             (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && uri.IsLoopback)))
        {
            safeUrl = trimmed;
            return true;
        }

        return false;
    }

    private static string MaskTokenPrefix(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return "(empty)";
        }

        var trimmed = token.Trim();
        return trimmed.Length <= 8 ? "****" : $"{trimmed[..6]}...";
    }

    private async Task<string> GetStoreCurrencyCodeAsync(CancellationToken ct)
    {
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode))
            {
                return runtime.Merchello.StoreCurrencyCode;
            }
        }

        return _settings.StoreCurrencyCode;
    }

    /// <summary>
    /// Get all available payment providers discovered from assemblies
    /// </summary>
    [HttpGet("payment-providers/available")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<List<PaymentProviderDto>>(StatusCodes.Status200OK)]
    public async Task<List<PaymentProviderDto>> GetAvailableProviders(CancellationToken cancellationToken = default)
    {
        var providers = await providerManager.GetAvailableProvidersAsync(cancellationToken);
        return providers.Select(MapToProviderDto).ToList();
    }

    /// <summary>
    /// Get all configured payment provider settings
    /// </summary>
    [HttpGet("payment-providers")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<List<PaymentProviderSettingDto>>(StatusCodes.Status200OK)]
    public async Task<List<PaymentProviderSettingDto>> GetProviderSettings(CancellationToken cancellationToken = default)
    {
        var settings = await providerManager.GetProviderSettingsAsync(cancellationToken);
        var providers = await providerManager.GetAvailableProvidersAsync(cancellationToken);

        List<PaymentProviderSettingDto> result = [];
        foreach (var setting in settings.OrderBy(s => s.SortOrder))
        {
            var provider = providers.FirstOrDefault(p =>
                string.Equals(p.Metadata.Alias, setting.ProviderAlias, StringComparison.OrdinalIgnoreCase));
            result.Add(await MapToSettingDtoAsync(setting, provider, cancellationToken));
        }

        return result;
    }

    /// <summary>
    /// Get a specific payment provider setting by ID
    /// </summary>
    [HttpGet("payment-providers/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<PaymentProviderSettingDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetProviderSetting(Guid id, CancellationToken cancellationToken = default)
    {
        var setting = await providerManager.GetProviderSettingAsync(id, cancellationToken);
        if (setting == null)
        {
            return NotFound();
        }

        var provider = await providerManager.GetProviderAsync(setting.ProviderAlias, requireEnabled: false, cancellationToken);
        return Ok(await MapToSettingDtoAsync(setting, provider, cancellationToken));
    }

    /// <summary>
    /// Get configuration fields for a payment provider
    /// </summary>
    [HttpGet("payment-providers/{alias}/fields")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<List<ProviderConfigurationFieldDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetProviderFields(string alias, CancellationToken cancellationToken = default)
    {
        var provider = await providerManager.GetProviderAsync(alias, requireEnabled: false, cancellationToken);
        if (provider == null)
        {
            return NotFound($"Provider '{alias}' not found.");
        }

        var fields = await provider.Provider.GetConfigurationFieldsAsync(cancellationToken);
        var result = fields.Select(MapToFieldDto).ToList();

        return Ok(result);
    }

    /// <summary>
    /// Create a new payment provider setting (enable a provider)
    /// </summary>
    [HttpPost("payment-providers")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<PaymentProviderSettingDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CreateProviderSetting(
        [FromBody] CreatePaymentProviderDto request,
        CancellationToken cancellationToken = default)
    {
        if (await EnsureGlobalMutationAllowedAsync(cancellationToken) is { } forbidden)
        {
            return forbidden;
        }

        // Verify provider exists
        var provider = await providerManager.GetProviderAsync(request.ProviderAlias, requireEnabled: false, cancellationToken);
        if (provider == null)
        {
            return NotFound($"Provider '{request.ProviderAlias}' not found.");
        }

        // Check if already configured
        var existingSettings = await providerManager.GetProviderSettingsAsync(cancellationToken);
        if (existingSettings.Any(s => s.ProviderAlias == request.ProviderAlias))
        {
            return BadRequest($"Provider '{request.ProviderAlias}' is already configured.");
        }

        string? serializedConfig = null;
        if (request.Configuration != null)
        {
            var createFields = (await provider.Provider.GetConfigurationFieldsAsync(cancellationToken)).ToList();
            var filteredCreateConfig = ProviderSettingsMaskingHelper.FilterToDeclaredKeys(request.Configuration, createFields);
            serializedConfig = JsonSerializer.Serialize(filteredCreateConfig);
        }

        var setting = new PaymentProviderSetting
        {
            ProviderAlias = request.ProviderAlias,
            DisplayName = request.DisplayName ?? provider.Metadata.DisplayName,
            IsEnabled = request.IsEnabled,
            IsTestMode = request.IsTestMode,
            IsVaultingEnabled = provider.Metadata.SupportsVaultedPayments && request.IsVaultingEnabled,
            Configuration = serializedConfig,
            SortOrder = existingSettings.GetNextSortOrder(s => s.SortOrder)
        };

        var result = await providerManager.SaveProviderSettingAsync(setting, cancellationToken);
        if (!result.Success)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Failed to create provider setting.");
        }

        return Ok(await MapToSettingDtoAsync(result.ResultObject!, provider, cancellationToken));
    }

    /// <summary>
    /// Update a payment provider setting
    /// </summary>
    [HttpPut("payment-providers/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<PaymentProviderSettingDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateProviderSetting(
        Guid id,
        [FromBody] UpdatePaymentProviderDto request,
        CancellationToken cancellationToken = default)
    {
        if (await EnsureGlobalMutationAllowedAsync(cancellationToken) is { } forbidden)
        {
            return forbidden;
        }

        var setting = await providerManager.GetProviderSettingAsync(id, cancellationToken);
        if (setting == null)
        {
            return NotFound();
        }

        var provider = await providerManager.GetProviderAsync(setting.ProviderAlias, requireEnabled: false, cancellationToken);
        var nextIsTestMode = request.IsTestMode ?? setting.IsTestMode;
        var crossingGlobalToStore = ProviderSettingsMaskingHelper.IsCrossingGlobalToStoreOverride(
            setting.StoreId,
            storeContext);
        var testModeChanged = setting.IsTestMode != nextIsTestMode;
        string? nextConfiguration = null;

        if (request.Configuration == null)
        {
            if (setting.HasUnreadableConfiguration)
            {
                if (crossingGlobalToStore)
                {
                    return BadRequest("Cannot inherit global provider credentials into a store override. Please enter credentials for this store.");
                }

                if (testModeChanged)
                {
                    return BadRequest("Credentials must be re-entered when switching between Live and Test mode.");
                }
            }

            if (crossingGlobalToStore || testModeChanged)
            {
                var fields = provider != null
                    ? (await provider.Provider.GetConfigurationFieldsAsync(cancellationToken)).ToList()
                    : [];
                var sensitiveKeys = ProviderSettingsMaskingHelper.GetSensitiveKeys(fields);
                var existingValues = ProviderSettingsMaskingHelper.ParseSettingsAsStrings(setting.Configuration);

                if (crossingGlobalToStore &&
                    ProviderSettingsMaskingHelper.HasStoredSensitiveValuesNotReentered(null, existingValues, sensitiveKeys))
                {
                    return BadRequest("Cannot inherit global provider credentials into a store override. Please enter credentials for this store.");
                }

                if (testModeChanged &&
                    ProviderSettingsMaskingHelper.HasStoredSensitiveValuesNotReentered(null, existingValues, sensitiveKeys))
                {
                    return BadRequest("Credentials must be re-entered when switching between Live and Test mode.");
                }
            }

            setting.PreserveExistingConfiguration = true;
        }
        else
        {
            var fields = provider != null
                ? (await provider.Provider.GetConfigurationFieldsAsync(cancellationToken)).ToList()
                : [];
            var sensitiveKeys = ProviderSettingsMaskingHelper.GetSensitiveKeys(fields);
            var existingValues = ProviderSettingsMaskingHelper.ParseSettingsAsStrings(setting.Configuration);
            var filteredSubmitted = ProviderSettingsMaskingHelper.FilterToDeclaredKeys(request.Configuration, fields);

            if (setting.HasUnreadableConfiguration)
            {
                var missingRequiredSensitive = fields
                    .Where(f => f.IsRequired && f.IsSensitive && !string.IsNullOrWhiteSpace(f.Key))
                    .Where(f => !filteredSubmitted.TryGetValue(f.Key, out var submittedVal) ||
                                string.IsNullOrWhiteSpace(submittedVal) ||
                                ProviderSettingsMaskingHelper.IsMaskedValue(submittedVal))
                    .Select(f => f.Label)
                    .ToList();
                var hasAnyReenteredSecret = sensitiveKeys.Any(k =>
                    filteredSubmitted.TryGetValue(k, out var val) &&
                    !string.IsNullOrWhiteSpace(val) &&
                    !ProviderSettingsMaskingHelper.IsMaskedValue(val));

                if (ProviderSettingsMaskingHelper.HasMaskedSensitiveValues(filteredSubmitted, sensitiveKeys) ||
                    missingRequiredSensitive.Count > 0 ||
                    (sensitiveKeys.Count > 0 && !hasAnyReenteredSecret))
                {
                    return BadRequest("Stored provider credentials could not be decrypted. Please re-enter credentials before saving configuration changes.");
                }
            }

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

            if (testModeChanged &&
                (ProviderSettingsMaskingHelper.HasMaskedSensitiveValues(filteredSubmitted, sensitiveKeys) ||
                 ProviderSettingsMaskingHelper.HasStoredSensitiveValuesNotReentered(filteredSubmitted, existingValues, sensitiveKeys)))
            {
                return BadRequest("Credentials must be re-entered when switching between Live and Test mode.");
            }

            if (targetChanged &&
                (ProviderSettingsMaskingHelper.HasMaskedSensitiveValues(filteredSubmitted, sensitiveKeys) ||
                 ProviderSettingsMaskingHelper.HasStoredSensitiveValuesNotReentered(filteredSubmitted, existingValues, sensitiveKeys)))
            {
                return BadRequest("Credentials must be re-entered when changing the provider target host or domain.");
            }

            var mergedValues = ProviderSettingsMaskingHelper.MergeWithExistingSecrets(
                filteredSubmitted,
                (crossingGlobalToStore || targetChanged || testModeChanged || setting.HasUnreadableConfiguration) ? null : existingValues,
                sensitiveKeys);

            nextConfiguration = JsonSerializer.Serialize(mergedValues);
            setting.PreserveExistingConfiguration = false;
        }

        if (request.DisplayName != null)
        {
            setting.DisplayName = request.DisplayName;
        }

        if (request.IsEnabled.HasValue)
        {
            setting.IsEnabled = request.IsEnabled.Value;
        }

        if (request.IsTestMode.HasValue)
        {
            setting.IsTestMode = request.IsTestMode.Value;
        }

        if (request.IsVaultingEnabled.HasValue)
        {
            setting.IsVaultingEnabled = request.IsVaultingEnabled.Value;
        }

        if (nextConfiguration != null)
        {
            setting.Configuration = nextConfiguration;
        }

        setting.DateUpdated = DateTime.UtcNow;

        var result = await providerManager.SaveProviderSettingAsync(setting, cancellationToken);
        if (!result.Success)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Failed to update provider setting.");
        }

        provider = await providerManager.GetProviderAsync(setting.ProviderAlias, requireEnabled: false, cancellationToken);
        return Ok(await MapToSettingDtoAsync(result.ResultObject!, provider, cancellationToken));
    }

    /// <summary>
    /// Delete a payment provider setting
    /// </summary>
    [HttpDelete("payment-providers/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteProviderSetting(Guid id, CancellationToken cancellationToken = default)
    {
        if (await EnsureGlobalMutationAllowedAsync(cancellationToken) is { } forbidden)
        {
            return forbidden;
        }

        var result = await providerManager.DeleteProviderSettingAsync(id, cancellationToken);
        if (!result.Success)
        {
            return NotFound();
        }

        return NoContent();
    }

    /// <summary>
    /// Toggle payment provider enabled status
    /// </summary>
    [HttpPut("payment-providers/{id:guid}/toggle")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<PaymentProviderSettingDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ToggleProvider(
        Guid id,
        [FromBody] TogglePaymentProviderDto request,
        CancellationToken cancellationToken = default)
    {
        if (await EnsureGlobalMutationAllowedAsync(cancellationToken) is { } forbidden)
        {
            return forbidden;
        }

        var existingSetting = await providerManager.GetProviderSettingAsync(id, cancellationToken);
        var providerAlias = existingSetting?.ProviderAlias;

        var result = await providerManager.SetProviderEnabledAsync(id, request.IsEnabled, cancellationToken);
        if (!result.Success)
        {
            return NotFound();
        }

        var provider = !string.IsNullOrWhiteSpace(providerAlias)
            ? await providerManager.GetProviderAsync(providerAlias, requireEnabled: false, cancellationToken)
            : null;
        var setting = provider?.Setting ?? await providerManager.GetProviderSettingAsync(id, cancellationToken);
        if (setting == null)
        {
            return NotFound();
        }

        provider ??= await providerManager.GetProviderAsync(setting.ProviderAlias, requireEnabled: false, cancellationToken);
        return Ok(await MapToSettingDtoAsync(setting, provider, cancellationToken));
    }

    /// <summary>
    /// Reorder payment providers
    /// </summary>
    [HttpPut("payment-providers/reorder")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ReorderProviders(
        [FromBody] ReorderPaymentProvidersDto request,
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

        var result = await providerManager.UpdateProviderSortOrderAsync(request.OrderedIds, cancellationToken);
        if (!result.Success)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Failed to reorder providers.");
        }

        return Ok();
    }

    /// <summary>
    /// Test a payment provider configuration by creating a test payment session
    /// </summary>
    [HttpPost("payment-providers/{id:guid}/test")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<TestPaymentProviderResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> TestProvider(
        Guid id,
        [FromBody] TestPaymentProviderDto request,
        CancellationToken cancellationToken = default)
    {
        // 1. Get provider setting
        var setting = await providerManager.GetProviderSettingAsync(id, cancellationToken);
        if (setting == null)
        {
            return NotFound("Provider setting not found.");
        }

        if (await EnsureTestModeAndScopeAllowedAsync(setting, cancellationToken) is { } testModeError)
        {
            return testModeError;
        }

        // 2. Get provider instance
        var provider = await providerManager.GetProviderAsync(setting.ProviderAlias, requireEnabled: false, cancellationToken);
        if (provider == null)
        {
            return NotFound("Provider not found.");
        }

        // 3. Build test payment request with a generated test ID (not Guid.Empty)
        var testInvoiceId = Guid.NewGuid();

        // Build return/cancel URLs that point back to the backoffice
        var httpRequest = HttpContext.Request;
        var baseUrl = $"{httpRequest.Scheme}://{httpRequest.Host}";
        var returnUrl = $"{baseUrl}/umbraco#/merchello/payment-providers?test-return=true&sessionId={testInvoiceId}";
        var cancelUrl = $"{baseUrl}/umbraco#/merchello/payment-providers?test-cancel=true&sessionId={testInvoiceId}";

        var storeCurrency = await GetStoreCurrencyCodeAsync(cancellationToken);
        var paymentRequest = new PaymentRequest
        {
            InvoiceId = testInvoiceId,
            Amount = request.Amount,
            Currency = string.IsNullOrWhiteSpace(request.CurrencyCode) ? storeCurrency : request.CurrencyCode.Trim().ToUpperInvariant(),
            ReturnUrl = returnUrl,
            CancelUrl = cancelUrl,
            Description = "Test payment session",
            IsTestMode = true
        };

        // 4. Create response
        var response = new TestPaymentProviderResultDto
        {
            ProviderAlias = setting.ProviderAlias,
            ProviderName = setting.DisplayName ?? setting.ProviderAlias,
            TestInvoiceId = testInvoiceId,
            IntegrationType = PaymentIntegrationType.Redirect // Will be updated from session result
        };

        try
        {
            var sessionResult = await provider.Provider.CreatePaymentSessionAsync(paymentRequest, cancellationToken);

            response.IntegrationType = sessionResult.IntegrationType;
            response.IsSuccessful = sessionResult.Success;
            response.SessionId = sessionResult.SessionId;
            response.ClientToken = sessionResult.ClientToken;
            response.ClientSecret = sessionResult.ClientSecret;
            response.SdkConfiguration = sessionResult.SdkConfiguration;
            response.MethodAlias = sessionResult.MethodAlias;
            response.ErrorMessage = sessionResult.ErrorMessage;
            response.ErrorCode = sessionResult.ErrorCode;

            var unsafeUrlDetected = false;
            if (TryValidateSafeExternalHttpUrl(sessionResult.RedirectUrl, out var safeRedirectUrl))
            {
                response.RedirectUrl = safeRedirectUrl;
            }
            else
            {
                unsafeUrlDetected = true;
            }

            if (TryValidateSafeScriptUrl(sessionResult.JavaScriptSdkUrl, allowAppPluginsRelative: false, out var safeJsSdkUrl))
            {
                response.JavaScriptSdkUrl = safeJsSdkUrl;
            }
            else
            {
                unsafeUrlDetected = true;
            }

            if (TryValidateSafeScriptUrl(sessionResult.AdapterUrl, allowAppPluginsRelative: true, out var safeAdapterUrl))
            {
                response.AdapterUrl = safeAdapterUrl;
            }
            else
            {
                unsafeUrlDetected = true;
            }

            if (unsafeUrlDetected)
            {
                response.IsSuccessful = false;
                response.ErrorMessage = string.IsNullOrWhiteSpace(response.ErrorMessage)
                    ? "Provider returned an invalid or unsafe URL."
                    : response.ErrorMessage;
            }

            if (sessionResult.FormFields != null)
            {
                response.FormFields = sessionResult.FormFields.Select(f => new TestCheckoutFormFieldDto
                {
                    Key = f.Key,
                    Label = f.Label,
                    Description = f.Description,
                    FieldType = f.FieldType.ToString(),
                    IsRequired = f.IsRequired
                }).ToList();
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
    /// Process a test payment (for hosted fields/widget integration types).
    /// </summary>
    [HttpPost("payment-providers/{id:guid}/test/process-payment")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<PaymentResult>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ProcessTestPayment(
        Guid id,
        [FromBody] ProcessTestPaymentDto request,
        CancellationToken cancellationToken = default)
    {
        var setting = await providerManager.GetProviderSettingAsync(id, cancellationToken);
        if (setting == null)
        {
            return NotFound("Provider setting not found.");
        }

        if (await EnsureTestModeAndScopeAllowedAsync(setting, cancellationToken) is { } testModeError)
        {
            return testModeError;
        }

        var provider = await providerManager.GetProviderAsync(setting.ProviderAlias, requireEnabled: false, cancellationToken);
        if (provider == null)
        {
            return NotFound("Provider not found.");
        }

        try
        {
            var storeCurrency = await GetStoreCurrencyCodeAsync(cancellationToken);
            var processRequest = new ProcessPaymentRequest
            {
                InvoiceId = request.TestInvoiceId ?? Guid.NewGuid(),
                ProviderAlias = setting.ProviderAlias,
                MethodAlias = request.MethodAlias,
                SessionId = request.SessionId,
                PaymentMethodToken = request.PaymentMethodToken,
                FormData = request.FormData,
                Amount = request.Amount,
                CurrencyCode = string.IsNullOrWhiteSpace(request.CurrencyCode) ? storeCurrency : request.CurrencyCode.Trim().ToUpperInvariant(),
                IsTestMode = true // Skip features requiring production configuration
            };

            var result = await provider.Provider.ProcessPaymentAsync(processRequest, cancellationToken);
            return Ok(result);
        }
        catch (Exception ex)
        {
            return Ok(PaymentResult.Failed(ex.Message));
        }
    }

    /// <summary>
    /// Get express checkout client configuration for testing.
    /// </summary>
    [HttpGet("payment-providers/{id:guid}/test/express-config")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<ExpressCheckoutClientConfig>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetTestExpressConfig(
        Guid id,
        [FromQuery] string methodAlias,
        [FromQuery] decimal amount = 100m,
        CancellationToken cancellationToken = default)
    {
        var setting = await providerManager.GetProviderSettingAsync(id, cancellationToken);
        if (setting == null)
        {
            return NotFound("Provider setting not found.");
        }

        if (await EnsureTestModeAndScopeAllowedAsync(setting, cancellationToken) is { } testModeError)
        {
            return testModeError;
        }

        var provider = await providerManager.GetProviderAsync(setting.ProviderAlias, requireEnabled: false, cancellationToken);
        if (provider == null)
        {
            return NotFound("Provider not found.");
        }

        var storeCurrency = await GetStoreCurrencyCodeAsync(cancellationToken);
        var config = await provider.Provider.GetExpressCheckoutClientConfigAsync(
            methodAlias,
            amount,
            storeCurrency,
            cancellationToken);

        if (config == null)
        {
            return NotFound("Express checkout not supported for this method.");
        }

        if (!TryValidateSafeScriptUrl(config.SdkUrl, allowAppPluginsRelative: false, out _) ||
            !TryValidateSafeScriptUrl(config.CustomAdapterUrl, allowAppPluginsRelative: true, out _) ||
            (config.SdkConfig.TryGetValue("clientSdkUrl", out var clientSdkRaw) &&
             clientSdkRaw is string clientSdkUrl &&
             !TryValidateSafeScriptUrl(clientSdkUrl, allowAppPluginsRelative: false, out _)))
        {
            return BadRequest("Provider returned an invalid or unsafe script URL.");
        }

        return Ok(config);
    }

    /// <summary>
    /// Get available webhook event templates for simulation.
    /// </summary>
    [HttpGet("payment-providers/{id:guid}/test/webhook-events")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<List<WebhookEventTemplateDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetWebhookEventTemplates(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var setting = await providerManager.GetProviderSettingAsync(id, cancellationToken);
        if (setting == null)
        {
            return NotFound("Provider setting not found.");
        }

        var provider = await providerManager.GetProviderAsync(setting.ProviderAlias, requireEnabled: false, cancellationToken);
        if (provider == null)
        {
            return NotFound("Provider not found.");
        }

        var templates = await provider.Provider.GetWebhookEventTemplatesAsync(cancellationToken);
        var result = templates.Select(t => new WebhookEventTemplateDto
        {
            EventType = t.EventType,
            DisplayName = t.DisplayName,
            Description = t.Description,
            Category = t.Category.ToString().ToLowerInvariant()
        }).ToList();

        return Ok(result);
    }

    /// <summary>
    /// Simulate a webhook event for testing.
    /// Supports both template-based simulation (if provider implements templates)
    /// and manual payload testing (works for any provider).
    /// </summary>
    [HttpPost("payment-providers/{id:guid}/test/simulate-webhook")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<WebhookSimulationResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SimulateWebhook(
        Guid id,
        [FromBody] SimulateWebhookDto request,
        CancellationToken cancellationToken = default)
    {
        var setting = await providerManager.GetProviderSettingAsync(id, cancellationToken);
        if (setting == null)
        {
            return NotFound("Provider setting not found.");
        }

        if (await EnsureTestModeAndScopeAllowedAsync(setting, cancellationToken) is { } testModeError)
        {
            return testModeError;
        }

        var provider = await providerManager.GetProviderAsync(setting.ProviderAlias, requireEnabled: false, cancellationToken);
        if (provider == null)
        {
            return NotFound("Provider not found.");
        }

        var response = new WebhookSimulationResultDto();

        try
        {
            string payload;
            IDictionary<string, string> headers;

            // Use custom payload if provided, otherwise generate from template
            if (!string.IsNullOrEmpty(request.CustomPayload))
            {
                payload = request.CustomPayload;
                headers = new Dictionary<string, string>();
                response.ValidationSkipped = true; // Custom payloads won't have valid signatures
            }
            else
            {
                // Try to generate payload from provider template
                var storeCurrency = await GetStoreCurrencyCodeAsync(cancellationToken);
                var parameters = new TestWebhookParameters
                {
                    EventType = request.EventType,
                    TransactionId = request.TransactionId ?? $"test_{Guid.NewGuid():N}",
                    InvoiceId = request.InvoiceId ?? Guid.NewGuid(),
                    Amount = request.Amount,
                    Currency = storeCurrency,
                    DisputeOutcome = request.DisputeOutcome
                };

                (payload, headers) = await provider.Provider.GenerateTestWebhookPayloadAsync(parameters, cancellationToken);

                // If provider returned empty payload, it doesn't support template generation
                if (string.IsNullOrEmpty(payload) || payload == "{}")
                {
                    return Ok(new WebhookSimulationResultDto
                    {
                        Success = false,
                        ErrorMessage = "This provider does not support webhook template generation. Please provide a custom payload."
                    });
                }
            }

            response.Payload = payload;

            // Process the webhook (skip validation for test mode)
            // Add a special header to signal providers should skip signature validation
            response.ValidationSkipped = true;
            headers["X-Merchello-Skip-Validation"] = "true";
            var result = await provider.Provider.ProcessWebhookAsync(payload, headers, cancellationToken);

            response.Success = result.Success;
            response.EventTypeDetected = result.EventType?.ToString();
            response.TransactionId = result.TransactionId;
            response.InvoiceId = result.InvoiceId;
            response.Amount = result.Amount;
            response.ErrorMessage = result.ErrorMessage;

            if (result.Success && result.EventType.HasValue)
            {
                response.ActionsPerformed.Add($"Detected event: {result.EventType}");
                if (result.TransactionId != null)
                    response.ActionsPerformed.Add($"Transaction ID: {result.TransactionId}");
                if (result.Amount.HasValue)
                {
                    var amountCurrency = !string.IsNullOrWhiteSpace(result.CurrencyCode)
                        ? result.CurrencyCode
                        : await GetStoreCurrencyCodeAsync(cancellationToken);
                    var formatted = currencyService != null
                        ? currencyService.FormatAmount(result.Amount.Value, amountCurrency)
                        : $"{result.Amount.Value:N2} {amountCurrency}";
                    response.ActionsPerformed.Add($"Amount: {formatted}");
                }
            }
        }
        catch (Exception ex)
        {
            response.Success = false;
            response.ErrorMessage = ex.Message;
        }

        return Ok(response);
    }

    /// <summary>
    /// Test payment link generation for a provider.
    /// Creates a test invoice and generates a payment link.
    /// </summary>
    [HttpPost("payment-providers/{id:guid}/test/payment-link")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<TestPaymentLinkResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> TestPaymentLink(
        Guid id,
        [FromBody] TestPaymentLinkRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var setting = await providerManager.GetProviderSettingAsync(id, cancellationToken);
        if (setting == null)
        {
            return NotFound("Provider setting not found.");
        }

        if (await EnsureTestModeAndScopeAllowedAsync(setting, cancellationToken) is { } testModeError)
        {
            return testModeError;
        }

        var provider = await providerManager.GetProviderAsync(setting.ProviderAlias, requireEnabled: false, cancellationToken);
        if (provider == null)
        {
            return NotFound("Provider not found.");
        }

        if (!provider.Metadata.SupportsPaymentLinks)
        {
            return BadRequest("This provider does not support payment links.");
        }

        try
        {
            // Create a payment link request with test data
            var storeCurrency = await GetStoreCurrencyCodeAsync(cancellationToken);
            var linkRequest = new PaymentLinkRequest
            {
                InvoiceId = Guid.NewGuid(), // Dummy invoice ID for testing
                Amount = request.Amount > 0 ? request.Amount : 100.00m,
                Currency = storeCurrency,
                CustomerEmail = "test@example.com",
                CustomerName = "Test Customer",
                Description = "Test Payment Link",
                Metadata = new Dictionary<string, string>
                {
                    ["test"] = "true",
                    ["source"] = "admin-test"
                }
            };

            var result = await provider.Provider.CreatePaymentLinkAsync(linkRequest, cancellationToken);

            var paymentUrlValid = TryValidateSafeExternalHttpUrl(result.PaymentUrl, out var safePaymentUrl);
            return Ok(new TestPaymentLinkResultDto
            {
                Success = result.Success && paymentUrlValid,
                PaymentUrl = safePaymentUrl,
                ErrorMessage = paymentUrlValid
                    ? result.ErrorMessage
                    : (string.IsNullOrWhiteSpace(result.ErrorMessage)
                        ? "Provider returned an invalid or unsafe payment URL."
                        : result.ErrorMessage)
            });
        }
        catch (Exception ex)
        {
            return Ok(new TestPaymentLinkResultDto
            {
                Success = false,
                ErrorMessage = ex.Message
            });
        }
    }

    /// <summary>
    /// Get a preview of payment methods as they will appear at checkout.
    /// Shows which methods are active vs hidden due to deduplication when
    /// multiple providers offer the same method type.
    /// </summary>
    [HttpGet("payment-providers/checkout-preview")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<CheckoutPaymentPreviewDto>(StatusCodes.Status200OK)]
    public async Task<CheckoutPaymentPreviewDto> GetCheckoutPreview(CancellationToken cancellationToken = default)
    {
        return await providerManager.GetCheckoutPreviewAsync(cancellationToken);
    }

    // ============================================
    // Vault Testing Endpoints
    // ============================================

    /// <summary>
    /// Create a vault setup session for testing.
    /// Tests the provider's ability to create a SetupIntent or equivalent.
    /// </summary>
    [HttpPost("payment-providers/{id:guid}/test/vault-setup")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> TestVaultSetup(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var setting = await providerManager.GetProviderSettingAsync(id, cancellationToken);
        if (setting == null)
        {
            return NotFound("Provider setting not found.");
        }

        if (await EnsureTestModeAndScopeAllowedAsync(setting, cancellationToken) is { } testModeError)
        {
            return testModeError;
        }

        var provider = await providerManager.GetProviderAsync(setting.ProviderAlias, requireEnabled: false, cancellationToken);
        if (provider == null)
        {
            return NotFound("Provider not found.");
        }

        if (!provider.Metadata.SupportsVaultedPayments)
        {
            return BadRequest("This provider does not support vaulted payments.");
        }

        try
        {
            // Create a test customer ID for vault testing
            var testCustomerId = Guid.NewGuid();

            var request = new VaultSetupRequest
            {
                CustomerId = testCustomerId,
                CustomerEmail = "test@example.com",
                CustomerName = "Test Customer",
                ReturnUrl = $"{HttpContext.Request.Scheme}://{HttpContext.Request.Host}/umbraco#/merchello/payment-providers?vault-return=true",
                CancelUrl = $"{HttpContext.Request.Scheme}://{HttpContext.Request.Host}/umbraco#/merchello/payment-providers?vault-cancel=true"
            };

            var result = await provider.Provider.CreateVaultSetupSessionAsync(request, cancellationToken);

            var redirectUrlValid = TryValidateSafeExternalHttpUrl(result.RedirectUrl, out var safeVaultRedirectUrl);
            return Ok(new
            {
                success = result.Success && redirectUrlValid,
                setupSessionId = result.SetupSessionId,
                clientSecret = result.ClientSecret,
                redirectUrl = safeVaultRedirectUrl,
                providerCustomerId = result.ProviderCustomerId,
                errorMessage = redirectUrlValid
                    ? result.ErrorMessage
                    : (string.IsNullOrWhiteSpace(result.ErrorMessage)
                        ? "Provider returned an invalid or unsafe redirect URL."
                        : result.ErrorMessage)
            });
        }
        catch (Exception ex)
        {
            return Ok(new
            {
                success = false,
                errorMessage = ex.Message
            });
        }
    }

    /// <summary>
    /// Confirm a vault setup for testing.
    /// Confirms the payment method was saved with the provider.
    /// </summary>
    [HttpPost("payment-providers/{id:guid}/test/vault-confirm")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> TestVaultConfirm(
        Guid id,
        [FromBody] TestVaultConfirmRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var setting = await providerManager.GetProviderSettingAsync(id, cancellationToken);
        if (setting == null)
        {
            return NotFound("Provider setting not found.");
        }

        if (await EnsureTestModeAndScopeAllowedAsync(setting, cancellationToken) is { } testModeError)
        {
            return testModeError;
        }

        var provider = await providerManager.GetProviderAsync(setting.ProviderAlias, requireEnabled: false, cancellationToken);
        if (provider == null)
        {
            return NotFound("Provider not found.");
        }

        if (!provider.Metadata.SupportsVaultedPayments)
        {
            return BadRequest("This provider does not support vaulted payments.");
        }

        if (string.IsNullOrWhiteSpace(request.SetupSessionId))
        {
            return BadRequest("Setup session ID is required.");
        }

        logger?.LogInformation(
            "Backoffice user {User} invoked TestVaultConfirm on test-mode provider {ProviderAlias} (SetupSession={SetupPrefix}).",
            User?.Identity?.Name ?? "unknown",
            setting.ProviderAlias,
            MaskTokenPrefix(request.SetupSessionId));

        try
        {
            var confirmRequest = new VaultConfirmRequest
            {
                CustomerId = Guid.NewGuid(), // Test customer
                SetupSessionId = request.SetupSessionId,
                PaymentMethodToken = request.PaymentMethodToken,
                ProviderCustomerId = request.ProviderCustomerId
            };

            var result = await provider.Provider.ConfirmVaultSetupAsync(confirmRequest, cancellationToken);

            return Ok(new
            {
                success = result.Success,
                providerMethodId = result.ProviderMethodId,
                providerCustomerId = result.ProviderCustomerId,
                displayLabel = result.DisplayLabel,
                cardBrand = result.CardBrand,
                last4 = result.Last4,
                expiryMonth = result.ExpiryMonth,
                expiryYear = result.ExpiryYear,
                errorMessage = result.ErrorMessage
            });
        }
        catch (Exception ex)
        {
            return Ok(new
            {
                success = false,
                errorMessage = ex.Message
            });
        }
    }

    /// <summary>
    /// Test charging a vaulted payment method.
    /// </summary>
    [HttpPost("payment-providers/{id:guid}/test/vault-charge")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> TestVaultCharge(
        Guid id,
        [FromBody] TestVaultChargeRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var setting = await providerManager.GetProviderSettingAsync(id, cancellationToken);
        if (setting == null)
        {
            return NotFound("Provider setting not found.");
        }

        if (await EnsureTestModeAndScopeAllowedAsync(setting, cancellationToken) is { } testModeError)
        {
            return testModeError;
        }

        var provider = await providerManager.GetProviderAsync(setting.ProviderAlias, requireEnabled: false, cancellationToken);
        if (provider == null)
        {
            return NotFound("Provider not found.");
        }

        if (!provider.Metadata.SupportsVaultedPayments)
        {
            return BadRequest("This provider does not support vaulted payments.");
        }

        logger?.LogInformation(
            "Backoffice user {User} invoked TestVaultCharge on test-mode provider {ProviderAlias} (Method={MethodPrefix}, Amount={Amount}).",
            User?.Identity?.Name ?? "unknown",
            setting.ProviderAlias,
            MaskTokenPrefix(request.ProviderMethodId),
            request.Amount);

        try
        {
            var storeCurrency = await GetStoreCurrencyCodeAsync(cancellationToken);
            var chargeRequest = new ChargeVaultedMethodRequest
            {
                InvoiceId = Guid.NewGuid(), // Test invoice
                CustomerId = Guid.NewGuid(), // Test customer
                ProviderMethodId = request.ProviderMethodId,
                ProviderCustomerId = request.ProviderCustomerId,
                Amount = request.Amount,
                CurrencyCode = string.IsNullOrWhiteSpace(request.CurrencyCode) ? storeCurrency : request.CurrencyCode.Trim().ToUpperInvariant(),
                Description = "Test vault charge",
                IdempotencyKey = $"test_{Guid.NewGuid():N}"
            };

            var result = await provider.Provider.ChargeVaultedMethodAsync(chargeRequest, cancellationToken);

            return Ok(new
            {
                success = result.Success,
                transactionId = result.TransactionId,
                amount = result.Amount,
                errorMessage = result.ErrorMessage
            });
        }
        catch (Exception ex)
        {
            return Ok(new
            {
                success = false,
                errorMessage = ex.Message
            });
        }
    }

    /// <summary>
    /// Delete a vaulted payment method for testing.
    /// </summary>
    [HttpDelete("payment-providers/{id:guid}/test/vault/{providerMethodId}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> TestVaultDelete(
        Guid id,
        string providerMethodId,
        [FromQuery] string? providerCustomerId = null,
        CancellationToken cancellationToken = default)
    {
        var setting = await providerManager.GetProviderSettingAsync(id, cancellationToken);
        if (setting == null)
        {
            return NotFound("Provider setting not found.");
        }

        if (await EnsureTestModeAndScopeAllowedAsync(setting, cancellationToken) is { } testModeError)
        {
            return testModeError;
        }

        var provider = await providerManager.GetProviderAsync(setting.ProviderAlias, requireEnabled: false, cancellationToken);
        if (provider == null)
        {
            return NotFound("Provider not found.");
        }

        if (!provider.Metadata.SupportsVaultedPayments)
        {
            return BadRequest("This provider does not support vaulted payments.");
        }

        logger?.LogInformation(
            "Backoffice user {User} invoked TestVaultDelete on test-mode provider {ProviderAlias} (Method={MethodPrefix}).",
            User?.Identity?.Name ?? "unknown",
            setting.ProviderAlias,
            MaskTokenPrefix(providerMethodId));

        try
        {
            var success = await provider.Provider.DeleteVaultedMethodAsync(
                providerMethodId,
                providerCustomerId,
                cancellationToken);

            return Ok(new { success });
        }
        catch (Exception ex)
        {
            return Ok(new
            {
                success = false,
                errorMessage = ex.Message
            });
        }
    }

    // ============================================
    // Payment Method Settings Endpoints
    // ============================================

    /// <summary>
    /// Get all payment methods for a provider with their current settings.
    /// </summary>
    [HttpGet("payment-providers/{id:guid}/methods")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<List<PaymentMethodSettingDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetProviderMethods(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        // 1. Get provider setting
        var setting = await providerManager.GetProviderSettingAsync(id, cancellationToken);
        if (setting == null)
        {
            return NotFound("Provider setting not found.");
        }

        // 2. Get provider instance
        var provider = await providerManager.GetProviderAsync(setting.ProviderAlias, requireEnabled: false, cancellationToken);
        if (provider == null)
        {
            return NotFound("Provider not found.");
        }

        // 3. Get method definitions from provider
        var methodDefinitions = provider.Provider.GetAvailablePaymentMethods();

        // 4. Get persisted method settings
        var methodSettings = await providerManager.GetMethodSettingsAsync(id, cancellationToken);

        // 5. Map to DTOs, merging definition with settings
        List<PaymentMethodSettingDto> result = [];
        // Hidden express methods have no checkout button to switch on, so listing them would only mislead
        foreach (var def in methodDefinitions.Where(d => d.ShowInCheckoutByDefault || !d.IsExpressCheckout))
        {
            var persisted = methodSettings.FirstOrDefault(ms =>
                string.Equals(ms.MethodAlias, def.Alias, StringComparison.OrdinalIgnoreCase));

            var iconHtml = def.IconHtml
                ?? ProviderBrandLogoCatalog.GetPaymentMethodIconHtml(
                    def.Alias,
                    provider.Metadata.Alias,
                    def.MethodType);

            // Resolve icon media URL if a custom icon is set
            string? iconMediaUrl = null;
            if (persisted?.IconMediaKey.HasValue == true)
            {
                iconMediaUrl = ResolveMediaUrl(persisted.IconMediaKey.Value);
            }

            result.Add(new PaymentMethodSettingDto
            {
                MethodAlias = def.Alias,
                DisplayName = persisted?.DisplayNameOverride ?? def.DisplayName,
                DefaultDisplayName = def.DisplayName,
                DisplayNameOverride = persisted?.DisplayNameOverride,
                Icon = def.Icon,
                IconHtml = iconHtml,
                IconMediaKey = persisted?.IconMediaKey,
                IconMediaUrl = iconMediaUrl,
                CheckoutStyleOverride = persisted?.CheckoutStyleOverride != null
                    ? new PaymentMethodCheckoutStyleDto
                    {
                        BackgroundColor = persisted.CheckoutStyleOverride.BackgroundColor,
                        BorderColor = persisted.CheckoutStyleOverride.BorderColor,
                        TextColor = persisted.CheckoutStyleOverride.TextColor,
                        SelectedBackgroundColor = persisted.CheckoutStyleOverride.SelectedBackgroundColor,
                        SelectedBorderColor = persisted.CheckoutStyleOverride.SelectedBorderColor,
                        SelectedTextColor = persisted.CheckoutStyleOverride.SelectedTextColor
                    }
                    : null,
                Description = def.Description,
                // Enabled by default, except opt-in methods, which shoppers don't see until switched on
                IsEnabled = (persisted?.IsEnabled ?? true) &&
                            (!def.IsCheckoutOptIn || persisted?.ShowInCheckout == true),
                SortOrder = persisted?.SortOrder ?? def.DefaultSortOrder,
                IsExpressCheckout = def.IsExpressCheckout,
                MethodType = def.MethodType,
                FeeType = persisted?.FeeType ?? Core.Payments.Models.PaymentFeeType.None,
                FeeAmount = persisted?.FeeAmount,
                FeeTaxGroupId = persisted?.FeeTaxGroupId,
                FeeSku = persisted?.FeeSku,
                SupportedRegions = def.SupportedRegions?.Select(r => new PaymentMethodRegionDto
                {
                    Code = r.Code,
                    Name = r.Name
                }).ToList()
            });
        }

        return Ok(result.OrderBy(m => m.SortOrder).ThenBy(m => m.DisplayName).ToList());
    }

    /// <summary>
    /// Update a payment method setting (enable/disable, display name, icon, style).
    /// </summary>
    [HttpPut("payment-providers/{id:guid}/methods/{alias}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<List<PaymentMethodSettingDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateMethodSetting(
        Guid id,
        string alias,
        [FromBody] UpdatePaymentMethodSettingDto request,
        CancellationToken cancellationToken = default)
    {
        if (await EnsureGlobalMutationAllowedAsync(cancellationToken) is { } forbidden)
        {
            return forbidden;
        }

        var existingSetting = await providerManager.GetProviderSettingAsync(id, cancellationToken);
        var providerAlias = existingSetting?.ProviderAlias;

        var result = await providerManager.UpdateMethodSettingAsync(id, alias, request, cancellationToken);
        if (!result.Success)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Failed to update method.");
        }

        var updatedProvider = !string.IsNullOrWhiteSpace(providerAlias)
            ? await providerManager.GetProviderAsync(providerAlias, requireEnabled: false, cancellationToken)
            : null;
        var effectiveSettingId = updatedProvider?.Setting?.Id ?? id;

        // Return the updated method settings list for the effective (possibly newly cloned store-override) setting
        return await GetProviderMethods(effectiveSettingId, cancellationToken);
    }

    /// <summary>
    /// Reorder payment methods for a provider.
    /// </summary>
    [HttpPut("payment-providers/{id:guid}/methods/reorder")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ReorderMethods(
        Guid id,
        [FromBody] List<string> orderedMethodAliases,
        CancellationToken cancellationToken = default)
    {
        if (await EnsureGlobalMutationAllowedAsync(cancellationToken) is { } forbidden)
        {
            return forbidden;
        }

        if (orderedMethodAliases == null || orderedMethodAliases.Count == 0)
        {
            return BadRequest("orderedMethodAliases is required.");
        }

        var result = await providerManager.UpdateMethodSortOrderAsync(id, orderedMethodAliases, cancellationToken);
        if (!result.Success)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Failed to reorder methods.");
        }

        return Ok();
    }

    // ============================================
    // Mapping Helpers
    // ============================================

    /// <summary>
    /// Resolves a media key to a URL.
    /// </summary>
    private string? ResolveMediaUrl(Guid mediaKey)
    {
        var media = mediaService.GetById(mediaKey);
        if (media == null)
        {
            return null;
        }

        if (mediaUrlGenerators.TryGetMediaPath(media.ContentType.Alias, media.GetValue<string>("umbracoFile"), out var mediaPath))
        {
            return mediaPath;
        }

        return null;
    }

    private static PaymentProviderDto MapToProviderDto(RegisteredPaymentProvider registered)
    {
        var meta = registered.Metadata;
        var iconHtml = meta.IconHtml ?? ProviderBrandLogoCatalog.GetPaymentProviderIconHtml(meta.Alias);
        // Get integration type from first payment method (providers can support multiple methods with different types)
        var firstMethod = registered.Provider.GetAvailablePaymentMethods().FirstOrDefault();
        return new PaymentProviderDto
        {
            Alias = meta.Alias,
            DisplayName = registered.DisplayName,
            Icon = meta.Icon,
            IconHtml = iconHtml,
            Description = meta.Description,
            SupportsRefunds = meta.SupportsRefunds,
            SupportsPartialRefunds = meta.SupportsPartialRefunds,
            IntegrationType = firstMethod?.IntegrationType ?? PaymentIntegrationType.Redirect,
            SupportsAuthAndCapture = meta.SupportsAuthAndCapture,
            SupportsPaymentLinks = meta.SupportsPaymentLinks,
            SupportsVaultedPayments = meta.SupportsVaultedPayments,
            RequiresWebhook = meta.RequiresWebhook,
            WebhookPath = meta.WebhookPath,
            IsEnabled = registered.IsEnabled,
            SettingId = registered.Setting?.Id,
            SetupInstructions = meta.SetupInstructions
        };
    }

    private async Task<PaymentProviderSettingDto> MapToSettingDtoAsync(
        PaymentProviderSetting setting,
        RegisteredPaymentProvider? provider,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string>? config = null;
        if (!string.IsNullOrEmpty(setting.Configuration))
        {
            var parsed = ProviderSettingsMaskingHelper.ParseSettingsAsStrings(setting.Configuration);
            if (parsed.Count > 0)
            {
                if (provider != null)
                {
                    var fields = await provider.Provider.GetConfigurationFieldsAsync(cancellationToken);
                    var sensitiveKeys = ProviderSettingsMaskingHelper.GetSensitiveKeys(fields);
                    config = ProviderSettingsMaskingHelper.MaskSensitiveValues(parsed, sensitiveKeys);
                }
                else
                {
                    // Unknown/unloaded provider: fail closed by masking all non-empty settings
                    var allKeys = parsed.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    config = ProviderSettingsMaskingHelper.MaskSensitiveValues(parsed, allKeys);
                }
            }
        }

        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var isStoreOverride = targetStoreId.HasValue && setting.StoreId == targetStoreId.Value;
        var inheritsGlobal = targetStoreId.HasValue && !setting.StoreId.HasValue;

        return new PaymentProviderSettingDto
        {
            Id = setting.Id,
            ProviderAlias = setting.ProviderAlias,
            DisplayName = setting.DisplayName ?? setting.ProviderAlias,
            IsEnabled = setting.IsEnabled,
            IsTestMode = setting.IsTestMode,
            IsVaultingEnabled = setting.IsVaultingEnabled,
            IsStoreOverride = isStoreOverride,
            InheritsGlobal = inheritsGlobal,
            Configuration = config,
            SortOrder = setting.SortOrder,
            DateCreated = setting.DateCreated,
            DateUpdated = setting.DateUpdated,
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
