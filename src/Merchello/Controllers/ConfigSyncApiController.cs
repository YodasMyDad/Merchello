using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Models;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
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
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IAuthorizationService? authorizationService = null) : MerchelloApiControllerBase
{
    private Task<bool> CanMutateGlobalTaxGroupsAsync(CancellationToken ct) =>
        GlobalResourceAuthorizationHelper.CanMutateGlobalResourceAsync(
            permissionEvaluator,
            backOfficeSecurityAccessor,
            multiStoreService,
            authorizationHelper,
            User,
            ct);

    /// <summary>
    /// The rights to make the same changes by hand. An import asks for them only when the file changes something, so a file
    /// with unchanged markets still imports without the right to change markets.
    /// </summary>
    private async Task<ConfigSyncImportContext> CreateImportContextAsync(CancellationToken ct) => new()
    {
        CanChangeSettings = await IsAllowedAsync(MerchelloAuthorizationPolicies.SettingsWrite),
        CanSeeMarkets = await IsAllowedAsync(MerchelloAuthorizationPolicies.CatalogRead),
        CanChangeMarkets = await IsAllowedAsync(MerchelloAuthorizationPolicies.CatalogWrite),
        CanChangeTaxGroups = await CanMutateGlobalTaxGroupsAsync(ct),
        CanChangeAdministratorSettings = GlobalResourceAuthorizationHelper.IsAdministrator(
            permissionEvaluator,
            backOfficeSecurityAccessor,
            authorizationHelper,
            User)
    };

    private async Task<bool> IsAllowedAsync(string policy) =>
        authorizationService != null &&
        (await authorizationService.AuthorizeAsync(User, resource: null, policy)).Succeeded;

    /// <summary>Returns every error, so that a person does not have to fix a file one error at a time.</summary>
    private IActionResult ImportError(CrudResult<ConfigSyncDiffResultDto> result)
    {
        var text = string.Join(" ", result.Messages.Select(m => m.Message));
        if (result.Messages.OfType<ConfigSyncPermissionMessage>().Any())
        {
            return StatusCode(StatusCodes.Status403Forbidden, text);
        }

        return result.Messages.Count == 1 ? CrudError(result)! : BadRequest(text);
    }

    /// <summary>
    /// Exports the configuration of the store. Markets need the right to see markets, as in the rest of the Backoffice.
    /// Without it the export still works, and names what it left out.
    /// </summary>
    [HttpGet("config-sync/export")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<StoreConfigSnapshotDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ExportConfig(CancellationToken ct = default)
    {
        var snapshot = await configSyncService.ExportAsync(ct);
        if (snapshot.Markets.Count > 0 && !await IsAllowedAsync(MerchelloAuthorizationPolicies.CatalogRead))
        {
            snapshot.Markets = [];
            snapshot.LeftOut = ["markets"];
        }

        return Ok(snapshot);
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
            IncludeReturnReasons = request.IncludeReturnReasons,
            Context = await CreateImportContextAsync(ct)
        };

        var result = await configSyncService.ImportAsync(dryRequest, ct);
        return result.Success ? Ok(result.ResultObject) : ImportError(result);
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
            request.Snapshot?.StoreSettings?.Checkout != null &&
            request.Snapshot.StoreSettings.IsInFile("checkout.customScriptUrl"))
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

        request.Context = await CreateImportContextAsync(ct);
        var result = await configSyncService.ImportAsync(request, ct);
        return result.Success ? Ok(result.ResultObject) : ImportError(result);
    }
}
