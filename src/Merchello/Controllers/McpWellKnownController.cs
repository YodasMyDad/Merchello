using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Merchello.Controllers;

/// <summary>
/// Path-scoped OAuth 2.1 Protected Resource Metadata (RFC 9728) and Authorization Server Metadata (RFC 8414)
/// endpoints for the built-in Merchello MCP server.
/// Intentionally path-scoped so they never collide with UCP discovery routes in <see cref="WellKnownController"/>.
/// </summary>
[ApiController]
[AllowAnonymous]
[EnableRateLimiting("mcp-oauth")]
public class McpWellKnownController(
    IMcpOAuthService oauthService,
    IMerchelloStoreSettingsService storeSettingsService) : ControllerBase
{
    [HttpGet(".well-known/oauth-protected-resource/merchello/mcp")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetProtectedResourceMetadata(CancellationToken ct = default)
    {
        if (!await oauthService.IsMcpEnabledAsync(ct))
        {
            return NotFound();
        }

        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var baseUrl = McpUrlHelper.ResolveBaseUrl(
            runtimeSettings,
            Request?.Scheme,
            Request?.Host.Value,
            Request?.PathBase.Value);

        var scopes = ResolveAdvertisedScopes(runtimeSettings.Mcp.AllowedScopes, runtimeSettings.Mcp.AllowWriteProposals);
        Response.Headers.CacheControl = "public, max-age=60";

        return Ok(new
        {
            resource = $"{baseUrl}{McpUrlHelper.McpEndpointPath}",
            authorization_servers = new[] { $"{baseUrl}{McpUrlHelper.OAuthIssuerPath}" },
            scopes_supported = scopes,
            bearer_methods_supported = new[] { "header" }
        });
    }

    [HttpGet(".well-known/oauth-authorization-server/merchello/oauth")]
    [HttpGet("merchello/oauth/.well-known/oauth-authorization-server")]
    [HttpGet("merchello/oauth/.well-known/openid-configuration")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetAuthorizationServerMetadata(CancellationToken ct = default)
    {
        if (!await oauthService.IsMcpEnabledAsync(ct))
        {
            return NotFound();
        }

        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var baseUrl = McpUrlHelper.ResolveBaseUrl(
            runtimeSettings,
            Request?.Scheme,
            Request?.Host.Value,
            Request?.PathBase.Value);

        var issuer = $"{baseUrl}{McpUrlHelper.OAuthIssuerPath}";
        var scopes = ResolveAdvertisedScopes(runtimeSettings.Mcp.AllowedScopes, runtimeSettings.Mcp.AllowWriteProposals);
        Response.Headers.CacheControl = "public, max-age=60";

        return Ok(new
        {
            issuer,
            authorization_endpoint = $"{issuer}/authorize",
            token_endpoint = $"{issuer}/token",
            registration_endpoint = $"{issuer}/register",
            revocation_endpoint = $"{issuer}/revoke",
            scopes_supported = scopes,
            response_types_supported = new[] { "code" },
            grant_types_supported = new[] { "authorization_code", "refresh_token" },
            token_endpoint_auth_methods_supported = new[] { "none", "client_secret_post" },
            code_challenge_methods_supported = new[] { "S256" }
        });
    }

    private static IReadOnlyList<string> ResolveAdvertisedScopes(
        IReadOnlyList<string>? allowedScopes,
        bool allowWriteProposals)
    {
        IEnumerable<string> candidates = allowWriteProposals
            ? McpScopes.AllNames
            : McpScopes.ReadOnlyNames;

        if (allowedScopes is { Count: > 0 })
        {
            var allowedSet = new HashSet<string>(allowedScopes, StringComparer.OrdinalIgnoreCase);
            candidates = candidates.Where(s =>
                string.Equals(s, McpScopes.McpRead, StringComparison.OrdinalIgnoreCase) ||
                allowedSet.Contains(s));
        }

        return candidates.ToArray();
    }
}
