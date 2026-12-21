using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Mcp.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// Umbraco Backoffice administration API for the built-in Merchello MCP server
/// (overview, OAuth 2.1 consent, connected AI apps, and scoped API keys).
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class McpAdminApiController(
    IMcpOverviewService overviewService,
    IMcpOAuthService oauthService,
    IMcpApiKeyService apiKeyService,
    IMcpJsonRpcDispatcher jsonRpcDispatcher,
    IMerchelloStoreSettingsService storeSettingsService,
    IMerchelloCurrentUserPermissionService currentUserPermissionService) : MerchelloApiControllerBase
{
    [HttpGet("mcp/overview")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<McpOverviewDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetOverview(CancellationToken ct = default)
    {
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(User))
        {
            return ForbidApiKeyAccess();
        }

        var currentUser = currentUserPermissionService.GetCurrentUser();
        var overview = await overviewService.GetOverviewAsync(
            currentUser,
            Request?.Scheme,
            Request?.Host.Value,
            Request?.PathBase.Value,
            ct);
        return Ok(overview);
    }

    [HttpPost("mcp/self-test")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<McpSelfTestResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> RunSelfTest(CancellationToken ct = default)
    {
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(User))
        {
            return ForbidApiKeyAccess();
        }

        var currentUser = currentUserPermissionService.GetCurrentUser();
        if (currentUser == null)
        {
            return Unauthorized();
        }

        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var baseUrl = McpUrlHelper.ResolveBaseUrl(
            runtimeSettings,
            Request?.Scheme,
            Request?.Host.Value,
            Request?.PathBase.Value);

        var probeResult = await jsonRpcDispatcher.RunSelfTestProbeAsync(currentUser, baseUrl, ct);
        return Ok(probeResult);
    }

    [HttpGet("mcp/grants")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<McpOAuthGrantListDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListGrants(CancellationToken ct = default)
    {
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(User))
        {
            return ForbidApiKeyAccess();
        }

        var list = await oauthService.ListConnectedGrantsAsync(ct);
        return Ok(list);
    }

    [HttpDelete("mcp/grants/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RevokeGrant(Guid id, CancellationToken ct = default)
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

        var result = await oauthService.RevokeGrantAsync(
            id,
            user.Key,
            user.Username ?? user.Name ?? user.Key.ToString("N"),
            ct);

        if (CrudError(result) is { } error)
        {
            return error;
        }

        return NoContent();
    }

    [HttpGet("mcp/api-keys")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<McpApiKeyListDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ListApiKeys(CancellationToken ct = default)
    {
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(User))
        {
            return ForbidApiKeyAccess();
        }

        var list = await apiKeyService.ListApiKeysAsync(ct);
        return Ok(list);
    }

    [HttpPost("mcp/api-keys")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<CreateMcpApiKeyResultDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateApiKey(
        [FromBody] CreateMcpApiKeyDto request,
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

        var result = await apiKeyService.CreateApiKeyAsync(new CreateMcpApiKeyParameters
        {
            Name = request?.Name ?? string.Empty,
            Scopes = request?.Scopes ?? [],
            RateLimitPerMinute = request?.RateLimitPerMinute,
            ExpiresInDays = request?.ExpiresInDays,
            AuthorizingUser = user
        }, ct);

        if (CrudError(result) is { } error)
        {
            return error;
        }

        return StatusCode(StatusCodes.Status201Created, result.ResultObject);
    }

    [HttpDelete("mcp/api-keys/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RevokeApiKey(Guid id, CancellationToken ct = default)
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

        var result = await apiKeyService.RevokeApiKeyAsync(
            id,
            user.Key,
            user.Username ?? user.Name ?? user.Key.ToString("N"),
            ct);

        if (CrudError(result) is { } error)
        {
            return error;
        }

        return NoContent();
    }

    [HttpGet("mcp/oauth/authorize-requests/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.AnyMerchelloCapability)]
    [ProducesResponseType<McpOAuthConsentRequestDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetAuthorizeRequest(Guid id, CancellationToken ct = default)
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

        var result = await oauthService.GetAuthorizeRequestForConsentAsync(id, user, ct);
        if (CrudError(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }

    [HttpPost("mcp/oauth/authorize-requests/{id:guid}/approve")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.AnyMerchelloCapability)]
    [ProducesResponseType<McpOAuthConsentDecisionResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ApproveAuthorizeRequest(
        Guid id,
        [FromBody] ApproveMcpOAuthConsentDto? request,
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

        var result = await oauthService.ApproveAuthorizeRequestAsync(
            id,
            request?.ApprovedScopes ?? [],
            user,
            ct);

        if (CrudError(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }

    [HttpPost("mcp/oauth/authorize-requests/{id:guid}/deny")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.AnyMerchelloCapability)]
    [ProducesResponseType<McpOAuthConsentDecisionResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DenyAuthorizeRequest(Guid id, CancellationToken ct = default)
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

        var result = await oauthService.DenyAuthorizeRequestAsync(id, user, ct);
        if (CrudError(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }

    private IActionResult ForbidApiKeyAccess() =>
        StatusCode(
            StatusCodes.Status403Forbidden,
            new { error = "M2M Admin API keys cannot access MCP administration or consent endpoints. Use an Umbraco Backoffice user session." });
}
