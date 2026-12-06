using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Middleware;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Merchello.Controllers;

/// <summary>
/// UCP v2026-08-25 Orders API controller.
/// </summary>
[ApiController]
[Route("api/v1/orders")]
[AllowAnonymous]
[EnableRateLimiting("ucp")]
public class UcpOrdersController(
    ICommerceProtocolManager protocolManager) : ControllerBase
{
    [HttpGet("{orderId}")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetOrder(string orderId, CancellationToken ct)
    {
        await protocolManager.GetAdaptersAsync(ct);

        var adapter = protocolManager.GetAdapter(ProtocolAliases.Ucp);
        if (adapter == null)
        {
            return NotFound(new { code = ProtocolErrorCodes.NotFound, content = "UCP protocol is not available." });
        }

        var agent = AgentAuthenticationMiddleware.GetAgentIdentity(HttpContext);
        var response = await adapter.GetOrderAsync(orderId, agent, ct);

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
