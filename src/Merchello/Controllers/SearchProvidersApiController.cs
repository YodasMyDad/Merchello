using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Search.Dtos;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers.Interfaces;
using Merchello.Core.Search.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// Backoffice API for discovering, activating, configuring, and rebuilding pluggable <see cref="ISearchProvider"/>s (P5.4).
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class SearchProvidersApiController(
    ISearchProviderManager searchProviderManager,
    IProductSearchService productSearchService) : MerchelloApiControllerBase
{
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
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ActivateSearchProvider(string key, CancellationToken ct = default)
    {
        var ok = await searchProviderManager.SetActiveProviderAsync(key, ct);
        return ok ? Ok(new { activated = key }) : NotFound($"Search provider '{key}' was not found.");
    }

    [HttpPut("search-providers/{key}/settings")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SaveSearchProviderSettings(
        string key,
        [FromBody] SaveSearchProviderSettingsDto dto,
        CancellationToken ct = default)
    {
        var ok = await searchProviderManager.SaveProviderSettingsAsync(key, dto.Configuration ?? [], ct);
        return ok ? Ok(new { saved = key }) : NotFound($"Search provider '{key}' was not found.");
    }

    [HttpPost("search-providers/rebuild")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<SearchIndexStats>(StatusCodes.Status200OK)]
    public async Task<IActionResult> RebuildSearchIndex(CancellationToken ct = default)
    {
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
