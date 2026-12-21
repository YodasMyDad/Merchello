using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Mcp.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// Exclusively Backoffice-authenticated API for reviewing, executing, cancelling, and completing
/// AI-staged write proposals (Umbraco Backoffice cookie or OpenIddict bearer authentication — MCP bearer tokens are rejected).
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class McpProposalsApiController(
    IMcpProposalService proposalService,
    IMerchelloStoreSettingsService storeSettingsService,
    IMerchelloCurrentUserPermissionService currentUserPermissionService) : MerchelloApiControllerBase
{
    private readonly IMerchelloStoreSettingsService _storeSettingsService = storeSettingsService;
    [HttpGet("mcp/proposals")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.AnyMerchelloCapability)]
    [ProducesResponseType<McpProposalPageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> QueryProposals(
        [FromQuery] McpProposalStatus? status = null,
        [FromQuery] McpActionKind? actionKind = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        CancellationToken ct = default)
    {
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(User))
        {
            return ForbidApiKeyAccess();
        }

        var user = currentUserPermissionService.GetCurrentUser();
        if (user == null)
        {
            return Unauthorized();
        }

        var result = await proposalService.QueryProposalsAsync(new McpProposalQueryParameters
        {
            Status = status,
            ActionKind = actionKind,
            CurrentUser = user,
            Page = page,
            PageSize = pageSize
        }, ct);

        return Ok(result);
    }

    [HttpGet("mcp/proposals/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.AnyMerchelloCapability)]
    [ProducesResponseType<McpProposalDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetProposal(Guid id, CancellationToken ct = default)
    {
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(User))
        {
            return ForbidApiKeyAccess();
        }

        var user = currentUserPermissionService.GetCurrentUser();
        if (user == null)
        {
            return Unauthorized();
        }

        var proposal = await proposalService.GetProposalForUserAsync(id, user, ct);
        return proposal == null ? NotFound() : Ok(proposal);
    }

    [HttpPost("mcp/proposals/{id:guid}/execute")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.AnyMerchelloCapability)]
    [ProducesResponseType<McpProposalDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> ExecuteProposal(
        Guid id,
        [FromBody] ExecuteMcpProposalDto? request,
        CancellationToken ct = default)
    {
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(User))
        {
            return ForbidApiKeyAccess();
        }

        if (IsMcpBearerTokenAttempt())
        {
            return Unauthorized(new { error = "mcp_token_forbidden", message = "MCP bearer tokens cannot execute proposals. Use Umbraco Backoffice." });
        }

        var user = currentUserPermissionService.GetCurrentUser();
        if (user == null)
        {
            return Unauthorized();
        }

        // Pass only request-origin fallback; McpProposalService resolves the proposal store's PublicBaseUrl inside proposalStoreScope.
        _ = _storeSettingsService;
        var requestBaseUrl = McpUrlHelper.ResolveBaseUrl(null, Request?.Scheme, Request?.Host.Value, Request?.PathBase.Value);

        var outcome = await proposalService.ExecuteAsync(id, request?.TypedConfirmation, user, requestBaseUrl, ct);
        if (!outcome.Succeeded)
        {
            return StatusCode(outcome.StatusCode, new
            {
                errorCode = outcome.ErrorCode,
                message = outcome.ErrorMessage,
                proposal = outcome.Proposal
            });
        }

        return Ok(outcome.Proposal);
    }

    [HttpPost("mcp/proposals/{id:guid}/cancel")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.AnyMerchelloCapability)]
    [ProducesResponseType<McpProposalDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CancelProposal(Guid id, CancellationToken ct = default)
    {
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(User))
        {
            return ForbidApiKeyAccess();
        }

        if (IsMcpBearerTokenAttempt())
        {
            return Unauthorized(new { error = "mcp_token_forbidden", message = "MCP bearer tokens cannot cancel proposals via Backoffice API." });
        }

        var user = currentUserPermissionService.GetCurrentUser();
        if (user == null)
        {
            return Unauthorized();
        }

        var outcome = await proposalService.CancelAsync(id, user, ct);
        if (!outcome.Succeeded)
        {
            return StatusCode(outcome.StatusCode, new
            {
                errorCode = outcome.ErrorCode,
                message = outcome.ErrorMessage
            });
        }

        return Ok(outcome.Proposal);
    }

    [HttpPost("mcp/proposals/{id:guid}/complete-handoff")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<McpProposalDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CompleteProviderHandoff(
        Guid id,
        [FromBody] CompleteProviderHandoffDto? request,
        CancellationToken ct = default)
    {
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(User))
        {
            return ForbidApiKeyAccess();
        }

        if (IsMcpBearerTokenAttempt())
        {
            return Unauthorized(new { error = "mcp_token_forbidden", message = "MCP bearer tokens cannot complete provider secret handoffs." });
        }

        var user = currentUserPermissionService.GetCurrentUser();
        if (user == null)
        {
            return Unauthorized();
        }

        // Pass only request-origin fallback; McpProposalService resolves the proposal store's PublicBaseUrl inside handoffStoreScope.
        var requestBaseUrl = McpUrlHelper.ResolveBaseUrl(null, Request?.Scheme, Request?.Host.Value, Request?.PathBase.Value);

        var outcome = await proposalService.CompleteProviderHandoffAsync(
            id,
            request ?? new CompleteProviderHandoffDto(),
            user,
            requestBaseUrl,
            ct);

        if (!outcome.Succeeded)
        {
            return StatusCode(outcome.StatusCode, new
            {
                errorCode = outcome.ErrorCode,
                message = outcome.ErrorMessage,
                proposal = outcome.Proposal
            });
        }

        return Ok(outcome.Proposal);
    }

    private bool IsMcpBearerTokenAttempt()
    {
        var auth = Request?.Headers.Authorization.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(auth) || !auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var token = auth["Bearer ".Length..].Trim();
        return token.StartsWith(McpCryptoHelper.AccessTokenPrefix, StringComparison.Ordinal) ||
               token.StartsWith(McpCryptoHelper.ApiKeyPrefix, StringComparison.Ordinal);
    }

    private IActionResult ForbidApiKeyAccess() =>
        StatusCode(
            StatusCodes.Status403Forbidden,
            new { error = "M2M Admin API keys cannot inspect or execute MCP proposals. Use an Umbraco Backoffice user session." });
}
