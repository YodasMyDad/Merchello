using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Search.Dtos;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers.Interfaces;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.Controllers;

/// <summary>
/// Backoffice API for discovering, activating, configuring, and rebuilding pluggable <see cref="ISearchProvider"/>s (P5.4).
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class SearchProvidersApiController(
    ISearchProviderManager searchProviderManager,
    IProductSearchService productSearchService,
    IMerchelloPermissionEvaluator? permissionEvaluator = null,
    IBackOfficeSecurityAccessor? backOfficeSecurityAccessor = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IAuthorizationHelper? authorizationHelper = null) : MerchelloApiControllerBase
{
    private Task<bool> CanMutateGlobalSearchAsync(CancellationToken ct) =>
        GlobalResourceAuthorizationHelper.CanMutateGlobalResourceAsync(
            permissionEvaluator,
            backOfficeSecurityAccessor,
            multiStoreService,
            authorizationHelper,
            User,
            ct);

    [HttpGet("search-providers")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<List<SearchProviderInfoDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSearchProviders(CancellationToken ct = default)
    {
        var providers = await searchProviderManager.GetProvidersAsync(ct);
        return Ok(providers.ToList());
    }

    [HttpPut("search-providers/{key}/activate")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ActivateSearchProvider(string key, CancellationToken ct = default)
    {
        if (!await CanMutateGlobalSearchAsync(ct))
        {
            return Forbid();
        }

        var ok = await searchProviderManager.SetActiveProviderAsync(key, ct);
        return ok ? Ok(new { activated = key }) : NotFound($"Search provider '{key}' was not found.");
    }

    [HttpPut("search-providers/{key}/settings")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SaveSearchProviderSettings(
        string key,
        [FromBody] SaveSearchProviderSettingsDto dto,
        CancellationToken ct = default)
    {
        if (!await CanMutateGlobalSearchAsync(ct))
        {
            return Forbid();
        }

        var ok = await searchProviderManager.SaveProviderSettingsAsync(key, dto.Configuration ?? [], ct);
        if (ok)
        {
            return Ok(new { saved = key });
        }

        // The manager refuses an existing provider's save only when stored credentials would follow a changed endpoint.
        var providers = await searchProviderManager.GetProvidersAsync(ct);
        return providers.Any(p => string.Equals(p.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase))
            ? BadRequest("Credentials must be re-entered when changing the provider target host or endpoint URL.")
            : NotFound($"Search provider '{key}' was not found.");
    }

    [HttpPost("search-providers/rebuild")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<SearchIndexStats>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> RebuildSearchIndex(CancellationToken ct = default)
    {
        if (!await CanMutateGlobalSearchAsync(ct))
        {
            return Forbid();
        }

        await productSearchService.RebuildIndexAsync(ct);
        var stats = await productSearchService.GetStatsAsync(ct);
        return Ok(stats);
    }

    [HttpGet("search-providers/stats")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrProvidersManage)]
    [ProducesResponseType<SearchIndexStats>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSearchIndexStats(CancellationToken ct = default)
    {
        return Ok(await productSearchService.GetStatsAsync(ct));
    }
}
