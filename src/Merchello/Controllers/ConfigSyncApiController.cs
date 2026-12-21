using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.Controllers;

/// <summary>
/// Backoffice API for deterministic JSON store configuration export, dry-run diff preview, and idempotent import (P6.1).
/// Strictly excludes customer PII, transactional orders, and encrypted provider secrets.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class ConfigSyncApiController(
    IStoreConfigSyncService configSyncService,
    IMerchelloPermissionEvaluator? permissionEvaluator = null,
    IBackOfficeSecurityAccessor? backOfficeSecurityAccessor = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IAuthorizationHelper? authorizationHelper = null,
    IStoreContext? storeContext = null,
    IMerchelloStoreSettingsService? storeSettingsService = null) : MerchelloApiControllerBase
{
    private Task<bool> CanMutateGlobalTaxGroupsAsync(CancellationToken ct) =>
        GlobalResourceAuthorizationHelper.CanMutateGlobalResourceAsync(
            permissionEvaluator,
            backOfficeSecurityAccessor,
            multiStoreService,
            authorizationHelper,
            User,
            ct);

    [HttpGet("config-sync/export")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<StoreConfigSnapshotDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ExportConfig(CancellationToken ct = default)
    {
        return Ok(await configSyncService.ExportAsync(ct));
    }

    [HttpPost("config-sync/preview")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<ConfigSyncDiffResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> PreviewImport(
        [FromBody] ConfigSyncImportRequestDto request,
        CancellationToken ct = default)
    {
        var dryRequest = new ConfigSyncImportRequestDto
        {
            Snapshot = request.Snapshot,
            DryRun = true,
            IncludeStoreSettings = request.IncludeStoreSettings,
            IncludeTaxGroups = request.IncludeTaxGroups,
            IncludeMarkets = request.IncludeMarkets,
            IncludeCustomOrderStatuses = request.IncludeCustomOrderStatuses,
            IncludeDocumentTemplates = request.IncludeDocumentTemplates,
            IncludeEmailTemplates = request.IncludeEmailTemplates,
            IncludeReturnReasons = request.IncludeReturnReasons
        };

        var result = await configSyncService.ImportAsync(dryRequest, ct);
        if (CrudError(result) is { } err) return err;
        return Ok(result.ResultObject);
    }

    [HttpPost("config-sync/import")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ConfigSyncDiffResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ImportConfig(
        [FromBody] ConfigSyncImportRequestDto request,
        CancellationToken ct = default)
    {
        if (!request.DryRun && storeContext is { IsAllStoresScope: true })
        {
            return Conflict(new
            {
                errors = new[]
                {
                    "Cannot import store configuration while 'All Stores' is selected. Select a specific store first."
                }
            });
        }

        if (!request.DryRun &&
            request.IncludeTaxGroups &&
            request.Snapshot?.TaxGroups is { Count: > 0 } &&
            !await CanMutateGlobalTaxGroupsAsync(ct))
        {
            return Forbid();
        }

        // Modifying Checkout.CustomScriptUrl injects executable JS onto PCI checkout pages and requires an
        // authenticated human Umbraco Administrator (rejects non-admin Settings.Write users and all M2M API keys).
        if (!request.DryRun &&
            request.IncludeStoreSettings &&
            request.Snapshot?.StoreSettings?.Checkout != null)
        {
            string? existingScriptUrl;
            if (storeSettingsService != null)
            {
                existingScriptUrl = (await storeSettingsService.GetStoreConfigurationAsync(ct))?.Checkout?.CustomScriptUrl;
            }
            else
            {
                existingScriptUrl = (await configSyncService.ExportAsync(ct))?.StoreSettings?.Checkout?.CustomScriptUrl;
            }

            var currentNormalized = (existingScriptUrl ?? string.Empty).Trim();
            var requestedNormalized = (request.Snapshot.StoreSettings.Checkout.CustomScriptUrl ?? string.Empty).Trim();
            if (!string.Equals(currentNormalized, requestedNormalized, StringComparison.Ordinal) &&
                !GlobalResourceAuthorizationHelper.IsAdministrator(
                    permissionEvaluator,
                    backOfficeSecurityAccessor,
                    authorizationHelper,
                    User))
            {
                return Forbid();
            }
        }

        var result = await configSyncService.ImportAsync(request, ct);
        if (CrudError(result) is { } err) return err;
        return Ok(result.ResultObject);
    }
}
