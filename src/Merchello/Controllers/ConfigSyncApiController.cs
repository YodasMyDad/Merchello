using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// Backoffice API for deterministic JSON store configuration export, dry-run diff preview, and idempotent import (P6.1).
/// Strictly excludes customer PII, transactional orders, and encrypted provider secrets.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class ConfigSyncApiController(
    IStoreConfigSyncService configSyncService) : MerchelloApiControllerBase
{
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
        return Ok(await configSyncService.PreviewDiffAsync(request, ct));
    }

    [HttpPost("config-sync/import")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ConfigSyncDiffResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ImportConfig(
        [FromBody] ConfigSyncImportRequestDto request,
        CancellationToken ct = default)
    {
        var result = await configSyncService.ImportAsync(request, ct);
        if (CrudError(result) is { } err) return err;
        return Ok(result.ResultObject);
    }
}
