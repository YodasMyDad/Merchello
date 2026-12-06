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
/// UCP v2026-08-25 Checkout Sessions API controller.
/// </summary>
[ApiController]
[Route("api/v1/checkout-sessions")]
[AllowAnonymous]
[EnableRateLimiting("ucp")]
public class UcpCheckoutSessionsController(
    ICommerceProtocolManager protocolManager) : ControllerBase
{
    [HttpPost]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateSession(
        [FromBody] UcpCreateSessionRequestDto request,
        CancellationToken ct)
    {
        var adapter = await GetUcpAdapterAsync(ct);
        if (adapter == null)
        {
            return NotFound(new { code = ProtocolErrorCodes.NotFound, content = "UCP protocol is not available." });
        }

        var agent = AgentAuthenticationMiddleware.GetAgentIdentity(HttpContext);
        var response = await adapter.CreateSessionAsync(request, agent, ct);
        return ToActionResult(response);
    }

    [HttpGet("{sessionId}")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetSession(string sessionId, CancellationToken ct)
    {
        var adapter = await GetUcpAdapterAsync(ct);
        if (adapter == null)
        {
            return NotFound(new { code = ProtocolErrorCodes.NotFound, content = "UCP protocol is not available." });
        }

        var agent = AgentAuthenticationMiddleware.GetAgentIdentity(HttpContext);
        var response = await adapter.GetSessionAsync(sessionId, agent, ct);
        return ToActionResult(response);
    }

    [HttpPut("{sessionId}")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateSession(
        string sessionId,
        [FromBody] UcpUpdateSessionRequestDto request,
        CancellationToken ct)
    {
        var adapter = await GetUcpAdapterAsync(ct);
        if (adapter == null)
        {
            return NotFound(new { code = ProtocolErrorCodes.NotFound, content = "UCP protocol is not available." });
        }

        var agent = AgentAuthenticationMiddleware.GetAgentIdentity(HttpContext);
        var response = await adapter.UpdateSessionAsync(sessionId, request, agent, ct);
        return ToActionResult(response);
    }

    [HttpPost("{sessionId}/complete")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CompleteSession(
        string sessionId,
        [FromBody] UcpCompleteSessionRequestDto request,
        CancellationToken ct)
    {
        var adapter = await GetUcpAdapterAsync(ct);
        if (adapter == null)
        {
            return NotFound(new { code = ProtocolErrorCodes.NotFound, content = "UCP protocol is not available." });
        }

        if (Request.Headers.TryGetValue(ProtocolHeaders.IdempotencyKey, out var idempotencyHeader) &&
            !string.IsNullOrWhiteSpace(idempotencyHeader))
        {
            request.IdempotencyKey = idempotencyHeader.ToString().Trim();
        }

        var agent = AgentAuthenticationMiddleware.GetAgentIdentity(HttpContext);
        var response = await adapter.CompleteSessionAsync(sessionId, request, agent, ct);
        return ToActionResult(response);
    }

    [HttpPost("{sessionId}/cancel")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CancelSession(string sessionId, CancellationToken ct)
    {
        var adapter = await GetUcpAdapterAsync(ct);
        if (adapter == null)
        {
            return NotFound(new { code = ProtocolErrorCodes.NotFound, content = "UCP protocol is not available." });
        }

        var agent = AgentAuthenticationMiddleware.GetAgentIdentity(HttpContext);
        var response = await adapter.CancelSessionAsync(sessionId, agent, ct);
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
