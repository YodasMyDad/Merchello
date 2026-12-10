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
    IStoreContext? storeContext = null) : MerchelloApiControllerBase
{
    private IUser? GetCurrentBackOfficeUser()
    {
        if (backOfficeSecurityAccessor?.BackOfficeSecurity?.CurrentUser is { } user)
        {
            return user;
        }

        if (authorizationHelper != null &&
            User?.Identity?.IsAuthenticated == true &&
            authorizationHelper.TryGetUmbracoUser(User, out var authUser))
        {
            return authUser;
        }

        return null;
    }

    private async Task<bool> CanMutateGlobalTaxGroupsAsync(CancellationToken ct)
    {
        if (permissionEvaluator == null || multiStoreService == null)
        {
            return true;
        }

        var currentUser = GetCurrentBackOfficeUser();
        if (currentUser == null)
        {
            return false;
        }

        if (permissionEvaluator.IsAdministrator(currentUser))
        {
            return true;
        }

        var allStores = await multiStoreService.GetAllStoresAsync(includeInactive: false, ct);
        if (allStores.Count <= 1)
        {
            return true;
        }

        var accessible = permissionEvaluator.FilterAccessibleStores(currentUser, allStores);
        return accessible.Count >= allStores.Count;
    }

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
            IncludeEmailTemplates = request.IncludeEmailTemplates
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

        var result = await configSyncService.ImportAsync(request, ct);
        if (CrudError(result) is { } err) return err;
        return Ok(result.ResultObject);
    }
}
