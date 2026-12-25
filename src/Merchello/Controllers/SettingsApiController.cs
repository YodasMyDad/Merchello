using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Auditing.Services.Interfaces;
using Merchello.Core.Auditing.Services.Parameters;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Dtos;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.Controllers;

/// <summary>
/// API controller for store settings
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class SettingsApiController(
    IOptions<MerchelloSettings> settings,
    IConfiguration configuration,
    ILocalityCatalog localityCatalog,
    MerchelloDataTypeInitializer dataTypeInitializer,
    IMerchelloStoreSettingsService storeSettingsService,
    ILogger<SettingsApiController> logger,
    ICurrencyService? currencyService = null,
    IInvoiceNumberGenerator? invoiceNumberGenerator = null,
    IStoreContext? storeContext = null,
    IMerchelloPermissionEvaluator? permissionEvaluator = null,
    IBackOfficeSecurityAccessor? backOfficeSecurityAccessor = null,
    IAuthorizationHelper? authorizationHelper = null,
    IAuditTrailService? auditTrailService = null,
    IAuditChangeDetector? auditChangeDetector = null) : MerchelloApiControllerBase
{
    private const int MaxReplaceAttempts = 3;
    private static readonly string[] DefaultOptionTypeAliases = ["colour", "size", "material", "pattern"];
    private static readonly string[] DefaultOptionUiAliases = ["dropdown", "colour", "image", "checkbox", "radiobutton"];

    /// <summary>
    /// Get store settings for the admin UI
    /// </summary>
    [HttpGet("settings")]
    [ProducesResponseType<StoreSettingsDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSettings(CancellationToken ct = default)
    {
        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var currencyCode = string.IsNullOrWhiteSpace(runtimeSettings.Merchello.StoreCurrencyCode)
            ? settings.Value.StoreCurrencyCode
            : runtimeSettings.Merchello.StoreCurrencyCode;
        var currencySymbol = currencyService != null
            ? currencyService.GetCurrency(currencyCode).Symbol
            : (string.IsNullOrWhiteSpace(runtimeSettings.Merchello.CurrencySymbol)
                ? settings.Value.CurrencySymbol
                : runtimeSettings.Merchello.CurrencySymbol);

        return Ok(new StoreSettingsDto
        {
            CurrencyCode = currencyCode,
            CurrencySymbol = currencySymbol,
            DefaultShippingCountry = runtimeSettings.Merchello.DefaultShippingCountry,
            StoreMode = runtimeSettings.IsSimpleMode ? "simple" : "advanced",
            IsSimpleMode = runtimeSettings.IsSimpleMode,
            DefaultWarehouseId = runtimeSettings.DefaultWarehouseId,
            SetupCompleted = runtimeSettings.SetupCompleted,
            InvoiceNumberPrefix = runtimeSettings.Merchello.InvoiceNumberPrefix,
            InvoiceNumberTemplate = runtimeSettings.Merchello.InvoiceNumberTemplate,
            MeasurementSystem = runtimeSettings.Merchello.MeasurementSystem,
            OrderRoundingMode = runtimeSettings.Merchello.OrderRoundingMode,
            DiscountSelectionMode = runtimeSettings.Merchello.DiscountSelectionMode,
            TaxCalculationSource = runtimeSettings.Merchello.TaxCalculationSource,
            PricesIncludeTax = runtimeSettings.Merchello.PricesIncludeTax,
            ShippingPricesIncludeTax = runtimeSettings.Merchello.ShippingPricesIncludeTax,
            EnableCrossBorderDynamicVat = runtimeSettings.Merchello.EnableCrossBorderDynamicVat,
            HomeTaxCountryCode = runtimeSettings.Merchello.HomeTaxCountryCode,
            FreezeBasketPrices = runtimeSettings.Merchello.FreezeBasketPrices,
            PriceFreezeDurationMinutes = runtimeSettings.Merchello.PriceFreezeDurationMinutes,
            LowStockThreshold = runtimeSettings.Merchello.LowStockThreshold
        });
    }

    /// <summary>
    /// Previews a rendered invoice number template using the configured IInvoiceNumberGenerator.
    /// </summary>
    [HttpGet("settings/invoice-number-preview")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<InvoiceNumberPreviewDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> PreviewInvoiceNumber(
        [FromQuery] string? template = null,
        [FromQuery] string? prefix = null,
        [FromQuery] long sequence = 42,
        CancellationToken ct = default)
    {
        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var effectivePrefix = string.IsNullOrWhiteSpace(prefix)
            ? runtimeSettings.Merchello.InvoiceNumberPrefix
            : prefix.Trim();
        var effectiveTemplate = string.IsNullOrWhiteSpace(template) ? null : template.Trim();

        var generator = invoiceNumberGenerator ?? new SequentialInvoiceNumberGenerator();
        var preview = generator.FormatNumber(new InvoiceNumberGenerationContext
        {
            Prefix = effectivePrefix,
            Template = effectiveTemplate,
            StoreKey = storeContext?.CurrentStoreKey ?? "default",
            Sequence = Math.Max(1, sequence),
            UtcNow = DateTime.UtcNow
        });

        return Ok(new InvoiceNumberPreviewDto
        {
            Preview = preview,
            NormalizedTemplate = effectiveTemplate
        });
    }

    /// <summary>
    /// Switches the store between Simple (single-location) and Advanced (multi-warehouse) mode.
    /// </summary>
    [HttpPut("settings/store-mode")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<StoreConfigurationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SwitchStoreMode(
        [FromBody] SwitchStoreModeDto request,
        CancellationToken ct)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.StoreMode))
        {
            return BadRequest("Store mode is required.");
        }

        var normalized = request.StoreMode.Trim().ToLowerInvariant();
        if (normalized is not ("simple" or "advanced"))
        {
            return BadRequest("Store mode must be 'simple' or 'advanced'.");
        }

        var targetMode = normalized == "advanced" ? StoreMode.Advanced : StoreMode.Simple;
        var result = await storeSettingsService.SwitchStoreModeAsync(targetMode, ct);
        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        await TryAuditSettingsChangeAsync(
            "StoreMode",
            targetMode.ToString(),
            $"Store mode switched to {targetMode}.",
            result.ResultObject?.StoreKey,
            ct: ct);

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Gets the list of supported ISO 4217 currencies with symbols and decimal precision.
    /// </summary>
    [HttpGet("currencies")]
    [ProducesResponseType<IReadOnlyList<CurrencyDto>>(StatusCodes.Status200OK)]
    public IActionResult GetCurrencies()
    {
        if (currencyService == null)
        {
            return Ok(Array.Empty<CurrencyDto>());
        }

        return Ok(currencyService.GetSupportedCurrencies());
    }

    /// <summary>
    /// Gets the DB-backed full store configuration payload for the root settings workspace.
    /// </summary>
    [HttpGet("settings/store-configuration")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<StoreConfigurationDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetStoreConfiguration(CancellationToken ct)
    {
        return Ok(await storeSettingsService.GetStoreConfigurationAsync(ct));
    }

    /// <summary>
    /// Replaces the whole store configuration. To change some settings and leave the others alone, use the PATCH action.
    /// </summary>
    /// <remarks>
    /// Send the <c>version</c> of the loaded settings to be refused with 409 when they changed in the meantime. Without
    /// it, the settings are replaced even if that undoes a change made by somebody else.
    /// </remarks>
    [HttpPut("settings/store-configuration")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<StoreConfigurationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SaveStoreConfiguration(
        [FromBody] StoreConfigurationDto configuration,
        CancellationToken ct)
    {
        if (RefuseOtherStore(configuration?.StoreKey) is { } refused)
        {
            return refused;
        }

        if (configuration == null)
        {
            return CrudErrors(await storeSettingsService.SaveStoreConfigurationAsync(configuration!, ct)) ?? BadRequest();
        }

        var loadedVersion = configuration.Version;
        for (var attempt = 1; ; attempt++)
        {
            var existing = await storeSettingsService.GetStoreConfigurationAsync(ct);
            if (ChangesAdministratorSettings(existing, configuration) && !IsAdministrator())
            {
                return Forbid();
            }

            // The save must replace exactly the settings that were checked above
            configuration.Version = loadedVersion ?? existing?.Version;
            var result = await storeSettingsService.SaveStoreConfigurationAsync(configuration, ct);
            if (IsConflict(result))
            {
                if (loadedVersion == null && existing?.Version != null && attempt < MaxReplaceAttempts)
                {
                    continue;
                }

                return Conflict(new { errors = GetErrors(result) });
            }

            if (CrudErrors(result) is { } error)
            {
                return error;
            }

            await AuditConfigurationChangeAsync(existing, result.ResultObject, ct);
            return Ok(result.ResultObject);
        }
    }

    /// <summary>
    /// Changes the given store settings and leaves all others alone.
    /// </summary>
    /// <remarks>
    /// When a setting no longer has its <c>expectedValue</c>, nothing is saved. The answer is then 409, with the current
    /// values in <c>settingConflicts</c>.
    /// </remarks>
    [HttpPatch("settings/store-configuration")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<StoreConfigurationDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ChangeStoreConfiguration(
        [FromBody] ChangeStoreConfigurationDto request,
        CancellationToken ct)
    {
        if (RefuseOtherStore(request?.StoreKey) is { } refused)
        {
            return refused;
        }

        var result = await storeSettingsService.ChangeStoreConfigurationAsync(new ChangeStoreConfigurationParameters
        {
            StoreKey = request?.StoreKey,
            Changes = request?.Changes ?? [],
            CanChangeAdministratorSettings = IsAdministrator()
        }, ct);

        if (result.Messages.OfType<AdministratorRequiredMessage>().Any())
        {
            return Forbid();
        }

        var settingConflicts = result.Messages.OfType<StoreSettingConflictMessage>().Select(m => m.Conflict).ToList();
        if (settingConflicts.Count > 0 || IsConflict(result))
        {
            return Conflict(new { errors = GetErrors(result), settingConflicts });
        }

        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        await AuditConfigurationChangeAsync(result.ResultObject!.Previous, result.ResultObject.Current, ct);
        return Ok(result.ResultObject.Current);
    }

    private IActionResult? RefuseOtherStore(string? requestedStoreKey)
    {
        if (storeContext is { IsAllStoresScope: true })
        {
            return Conflict(new
            {
                errors = new[]
                {
                    "Store configuration conflict: cannot save store settings while 'All Stores' is selected. Select a specific store first."
                }
            });
        }

        if (storeContext == null || string.IsNullOrWhiteSpace(requestedStoreKey))
        {
            return null;
        }

        var activeStoreKey = string.IsNullOrWhiteSpace(storeContext.CurrentStoreKey)
            ? "default"
            : storeContext.CurrentStoreKey.Trim().ToLowerInvariant();
        var requested = requestedStoreKey.Trim().ToLowerInvariant();
        return string.Equals(requested, activeStoreKey, StringComparison.OrdinalIgnoreCase)
            ? null
            : Conflict(new
            {
                errors = new[]
                {
                    $"Store configuration conflict: payload targets store '{requested}', but active store is '{activeStoreKey}'. Reload settings and try again."
                }
            });
    }

    /// <summary>
    /// The checkout script runs on payment pages, and the MCP settings open the store to AI clients. Both need an
    /// Umbraco administrator, never an API key.
    /// </summary>
    private static bool ChangesAdministratorSettings(StoreConfigurationDto? existing, StoreConfigurationDto requested)
    {
        var changesScript = requested.Checkout != null &&
            !string.Equals(
                (existing?.Checkout?.CustomScriptUrl ?? string.Empty).Trim(),
                (requested.Checkout.CustomScriptUrl ?? string.Empty).Trim(),
                StringComparison.Ordinal);
        return changesScript ||
            (requested.Mcp != null && HasMcpConfigurationChanged(existing?.Mcp, requested.Mcp));
    }

    private bool IsAdministrator() => GlobalResourceAuthorizationHelper.IsAdministrator(
        permissionEvaluator,
        backOfficeSecurityAccessor,
        authorizationHelper,
        HttpContext?.User);

    private static List<string?> GetErrors<T>(CrudResult<T> result) => result.Messages
        .Where(m => m.ResultMessageType == ResultMessageType.Error)
        .Select(m => m.Message)
        .ToList();

    private static bool IsConflict<T>(CrudResult<T> result) =>
        GetErrors(result).Any(e => e?.Contains("Store configuration conflict", StringComparison.OrdinalIgnoreCase) == true);

    private async Task AuditConfigurationChangeAsync(
        StoreConfigurationDto? before,
        StoreConfigurationDto? after,
        CancellationToken ct)
    {
        var detectedChanges = DetectStoreConfigChanges(before, after);
        await TryAuditSettingsChangeAsync(
            fieldName: detectedChanges.Count == 1 ? detectedChanges[0].FieldName : null,
            newValue: detectedChanges.Count == 1 ? detectedChanges[0].NewValue : null,
            description: detectedChanges.Count > 0
                ? $"Store configuration updated ({detectedChanges.Count} field{(detectedChanges.Count == 1 ? "" : "s")} changed)."
                : "Store configuration updated.",
            storeKey: after?.StoreKey,
            changes: detectedChanges.Count > 0 ? detectedChanges : null,
            ct: ct);
    }

    private static bool HasMcpConfigurationChanged(
        StoreConfigurationMcpDto? existing,
        StoreConfigurationMcpDto requested)
    {
        var baseline = existing ?? new StoreConfigurationMcpDto();

        if (baseline.Enabled != requested.Enabled ||
            baseline.AllowWriteProposals != requested.AllowWriteProposals ||
            baseline.DailyToolCallQuota != requested.DailyToolCallQuota ||
            baseline.DefaultRateLimitPerMinute != requested.DefaultRateLimitPerMinute)
        {
            return true;
        }

        var existingPublicBaseUrl = (baseline.PublicBaseUrl ?? string.Empty).Trim();
        var requestedPublicBaseUrl = (requested.PublicBaseUrl ?? string.Empty).Trim();
        if (!string.Equals(existingPublicBaseUrl, requestedPublicBaseUrl, StringComparison.Ordinal))
        {
            return true;
        }

        var existingScopes = NormalizeMcpScopes(baseline.AllowedScopes);
        var requestedScopes = NormalizeMcpScopes(requested.AllowedScopes);
        return !existingScopes.SetEquals(requestedScopes);
    }

    private static HashSet<string> NormalizeMcpScopes(IEnumerable<string>? scopes)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (scopes == null)
        {
            return result;
        }

        foreach (var scope in scopes)
        {
            if (!string.IsNullOrWhiteSpace(scope))
            {
                result.Add(scope.Trim());
            }
        }

        return result;
    }

    private IReadOnlyList<FieldChange> DetectStoreConfigChanges(
        StoreConfigurationDto? before,
        StoreConfigurationDto? after)
    {
        if (auditChangeDetector == null || before == null || after == null)
        {
            return [];
        }

        var changes = new List<FieldChange>();
        AppendPanelChanges("Store", before.Store, after.Store, changes);
        AppendPanelChanges("Checkout", before.Checkout, after.Checkout, changes);
        AppendPanelChanges("InvoiceReminders", before.InvoiceReminders, after.InvoiceReminders, changes);
        AppendPanelChanges("Policies", before.Policies, after.Policies, changes);
        AppendPanelChanges("AbandonedCheckout", before.AbandonedCheckout, after.AbandonedCheckout, changes);
        AppendPanelChanges("Email", before.Email, after.Email, changes);
        AppendPanelChanges("Ucp", before.Ucp, after.Ucp, changes);
        AppendPanelChanges("Mcp", before.Mcp, after.Mcp, changes);
        AppendPanelChanges("Reviews", before.Reviews, after.Reviews, changes);
        AppendPanelChanges("Returns", before.Returns, after.Returns, changes);
        AppendPanelChanges("BackInStock", before.BackInStock, after.BackInStock, changes);
        return changes;
    }

    private void AppendPanelChanges<T>(string prefix, T? before, T? after, List<FieldChange> target) where T : class
    {
        if (auditChangeDetector == null || before == null || after == null)
        {
            return;
        }

        foreach (var change in auditChangeDetector.DetectChanges(before, after))
        {
            target.Add(new FieldChange($"{prefix}.{change.FieldName}", change.OldValue, change.NewValue));
        }
    }

    private async Task TryAuditSettingsChangeAsync(
        string? fieldName,
        string? newValue,
        string description,
        string? storeKey,
        IReadOnlyList<FieldChange>? changes = null,
        CancellationToken ct = default)
    {
        if (auditTrailService == null)
        {
            return;
        }

        try
        {
            await auditTrailService.LogAsync(new LogAuditEntryParameters
            {
                StoreId = storeContext?.CurrentStoreId,
                EntityType = "StoreSettings",
                EntityId = storeContext?.CurrentStoreId ?? Guid.Empty,
                EntityReference = string.IsNullOrWhiteSpace(storeKey)
                    ? (storeContext?.CurrentStoreKey ?? "default")
                    : storeKey,
                Action = AuditAction.Updated,
                ActionDescription = description,
                FieldName = fieldName,
                NewValue = newValue,
                Changes = changes
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to record audit entry for StoreSettings change.");
        }
    }

    /// <summary>
    /// Get list of all countries for address dropdowns and admin configuration.
    /// For storefront country selection (countries warehouses can ship to),
    /// use the storefront API's shipping/countries endpoint instead.
    /// </summary>
    [HttpGet("countries")]
    [ProducesResponseType<List<CountryDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetCountries(CancellationToken ct)
    {
        var countries = await localityCatalog.GetStoreCountriesAsync(ct);
        var result = countries.Select(c => new CountryDto
        {
            Code = c.Code,
            Name = c.Name
        }).ToList();
        return Ok(result);
    }

    /// <summary>
    /// Get regions/states for a country
    /// </summary>
    [HttpGet("countries/{countryCode}/regions")]
    [ProducesResponseType<List<RegionDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetRegions(string countryCode, CancellationToken ct)
    {
        var regions = await localityCatalog.GetRegionsAsync(countryCode, ct);
        var result = regions.Select(r => new RegionDto
        {
            CountryCode = r.CountryCode,
            RegionCode = r.RegionCode,
            Name = r.Name
        }).ToList();
        return Ok(result);
    }

    /// <summary>
    /// Get product option settings (available option types and UI aliases)
    /// </summary>
    [HttpGet("settings/product-options")]
    [ProducesResponseType<ProductOptionSettingsDto>(StatusCodes.Status200OK)]
    public IActionResult GetProductOptionSettings()
    {
        var optionTypeAliases = ResolveAliases(
            configuration.GetSection("Merchello:OptionTypeAliases").Get<string[]>(),
            settings.Value.OptionTypeAliases,
            DefaultOptionTypeAliases);
        var optionUiAliases = ResolveAliases(
            configuration.GetSection("Merchello:OptionUiAliases").Get<string[]>(),
            settings.Value.OptionUiAliases,
            DefaultOptionUiAliases);

        return Ok(new ProductOptionSettingsDto
        {
            OptionTypeAliases = optionTypeAliases,
            OptionUiAliases = optionUiAliases,
            MaxProductOptions = settings.Value.MaxProductOptions,
            MaxOptionValuesPerOption = settings.Value.MaxOptionValuesPerOption
        });
    }

    private static string[] ResolveAliases(string[]? configuredAliases, string[]? boundAliases, string[] defaults)
    {
        if (configuredAliases is { Length: > 0 })
        {
            return NormalizeAliases(configuredAliases, defaults);
        }

        return NormalizeAliases(boundAliases, defaults);
    }

    private static string[] NormalizeAliases(IEnumerable<string>? aliases, string[] defaults)
    {
        var normalized = aliases?
            .Where(alias => !string.IsNullOrWhiteSpace(alias))
            .Select(alias => alias.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? [];

        return normalized.Length > 0 ? normalized : defaults;
    }

    /// <summary>
    /// Get the DataType key for the Product Description rich text editor.
    /// This key can be used by the frontend to load the DataType configuration
    /// from Umbraco's Management API.
    /// </summary>
    [HttpGet("settings/description-editor")]
    [ProducesResponseType<DescriptionEditorSettingsDto>(StatusCodes.Status200OK)]
    public IActionResult GetDescriptionEditorSettings()
    {
        try
        {
            var dataTypeKey = dataTypeInitializer.GetProductDescriptionDataTypeKey();
            return Ok(new DescriptionEditorSettingsDto
            {
                DataTypeKey = dataTypeKey,
                PropertyEditorUiAlias = MerchelloDataTypeInitializer.TIPTAP_PROPERTY_EDITOR_UI_ALIAS
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to get description editor settings");
            // Return fallback with null key - frontend will use default config
            return Ok(new DescriptionEditorSettingsDto
            {
                DataTypeKey = null,
                PropertyEditorUiAlias = MerchelloDataTypeInitializer.TIPTAP_PROPERTY_EDITOR_UI_ALIAS
            });
        }
    }
}
