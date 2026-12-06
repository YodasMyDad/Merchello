using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Middleware;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Merchello.Controllers;

/// <summary>
/// UCP v2026-08-25 Cart API controller.
/// </summary>
[ApiController]
[Route("api/v1/carts")]
[AllowAnonymous]
[EnableRateLimiting("ucp")]
public class UcpCartController(
    ICommerceProtocolManager protocolManager) : ControllerBase
{
    [HttpPost]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateCart(
        [FromBody] UcpCreateCartRequestDto request,
        CancellationToken ct)
    {
        var adapter = await GetUcpAdapterAsync(ct);
        if (adapter == null)
        {
            return NotFound(new { code = ProtocolErrorCodes.NotFound, content = "UCP protocol is not available." });
        }

        var agent = AgentAuthenticationMiddleware.GetAgentIdentity(HttpContext);
        var response = await adapter.CreateCartAsync(request, agent, ct);
        return ToActionResult(response);
    }

    [HttpGet("{cartId}")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetCart(string cartId, CancellationToken ct)
    {
        var adapter = await GetUcpAdapterAsync(ct);
        if (adapter == null)
        {
            return NotFound(new { code = ProtocolErrorCodes.NotFound, content = "UCP protocol is not available." });
        }

        var agent = AgentAuthenticationMiddleware.GetAgentIdentity(HttpContext);
        var response = await adapter.GetCartAsync(cartId, agent, ct);
        return ToActionResult(response);
    }

    [HttpPut("{cartId}")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateCart(
        string cartId,
        [FromBody] UcpUpdateCartRequestDto request,
        CancellationToken ct)
    {
        var adapter = await GetUcpAdapterAsync(ct);
        if (adapter == null)
        {
            return NotFound(new { code = ProtocolErrorCodes.NotFound, content = "UCP protocol is not available." });
        }

        var agent = AgentAuthenticationMiddleware.GetAgentIdentity(HttpContext);
        var response = await adapter.UpdateCartAsync(cartId, request, agent, ct);
        return ToActionResult(response);
    }

    [HttpPost("{cartId}/cancel")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CancelCart(string cartId, CancellationToken ct)
    {
        var adapter = await GetUcpAdapterAsync(ct);
        if (adapter == null)
        {
            return NotFound(new { code = ProtocolErrorCodes.NotFound, content = "UCP protocol is not available." });
        }

        var agent = AgentAuthenticationMiddleware.GetAgentIdentity(HttpContext);
        var response = await adapter.CancelCartAsync(cartId, agent, ct);
        return ToActionResult(response);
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
