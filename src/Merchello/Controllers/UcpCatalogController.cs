using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Core.Protocols.UCP.Dtos.Catalog;
using Merchello.Middleware;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Merchello.Controllers;

/// <summary>
/// UCP v2026-08-25 Catalog API controller exposing search_catalog, lookup_catalog, and get_product.
/// </summary>
[ApiController]
[Route("api/v1/catalog")]
[AllowAnonymous]
[EnableRateLimiting("ucp")]
public class UcpCatalogController(
    ICommerceProtocolManager protocolManager) : ControllerBase
{
    [HttpPost("search")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> SearchCatalog(
        [FromBody] UcpCatalogSearchRequestDto request,
        CancellationToken ct)
    {
        var adapter = await GetUcpAdapterAsync(ct);
        if (adapter == null)
        {
            return NotFound(new { code = ProtocolErrorCodes.NotFound, content = "UCP protocol is not available." });
        }

        ApplyAcceptLanguageHeader(request.Context, c => request.Context = c);
        var agent = AgentAuthenticationMiddleware.GetAgentIdentity(HttpContext);
        var response = await adapter.SearchCatalogAsync(request, agent, ct);
        return ToActionResult(response);
    }

    [HttpPost("lookup")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> LookupCatalog(
        [FromBody] UcpCatalogLookupRequestDto request,
        CancellationToken ct)
    {
        var adapter = await GetUcpAdapterAsync(ct);
        if (adapter == null)
        {
            return NotFound(new { code = ProtocolErrorCodes.NotFound, content = "UCP protocol is not available." });
        }

        ApplyAcceptLanguageHeader(request.Context, c => request.Context = c);
        var agent = AgentAuthenticationMiddleware.GetAgentIdentity(HttpContext);
        var response = await adapter.LookupCatalogAsync(request, agent, ct);
        return ToActionResult(response);
    }

    [HttpPost("product")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetProduct(
        [FromBody] UcpCatalogGetProductRequestDto request,
        CancellationToken ct)
    {
        var adapter = await GetUcpAdapterAsync(ct);
        if (adapter == null)
        {
            return NotFound(new { code = ProtocolErrorCodes.NotFound, content = "UCP protocol is not available." });
        }

        ApplyAcceptLanguageHeader(request.Context, c => request.Context = c);
        var agent = AgentAuthenticationMiddleware.GetAgentIdentity(HttpContext);
        var response = await adapter.GetCatalogProductAsync(request, agent, ct);
        return ToActionResult(response);
    }

    private void ApplyAcceptLanguageHeader(UcpCartContextDto? context, Action<UcpCartContextDto> setContext)
    {
        if (!string.IsNullOrWhiteSpace(context?.Language))
        {
            return;
        }

        var rawHeader = Request.Headers.AcceptLanguage.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(rawHeader))
        {
            return;
        }

        var primaryTag = rawHeader
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.Split(';', 2)[0].Trim())
            .FirstOrDefault(tag => !string.IsNullOrWhiteSpace(tag) && tag != "*");

        if (string.IsNullOrWhiteSpace(primaryTag))
        {
            return;
        }

        context ??= new UcpCartContextDto();
        context.Language = primaryTag;
        setContext(context);
    }

    private async Task<ICommerceProtocolAdapter?> GetUcpAdapterAsync(CancellationToken ct)
    {
        await protocolManager.GetAdaptersAsync(ct);
        return protocolManager.GetAdapter(ProtocolAliases.Ucp);
    }

    private IActionResult ToActionResult(ProtocolResponse response)
    {
        if (response.Success)
        {
            return StatusCode(response.StatusCode, response.Data);
        }

        return StatusCode(response.StatusCode, new
        {
            code = response.Error?.Code ?? ProtocolErrorCodes.BadRequest,
            content = response.Error?.Message ?? "Request failed.",
            continue_url = response.Error?.ContinueUrl
        });
    }
}
