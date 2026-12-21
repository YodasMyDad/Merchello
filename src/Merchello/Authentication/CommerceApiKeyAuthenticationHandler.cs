using System.Globalization;
using System.Text.Encodings.Web;
using Merchello.Core.ApiKeys.Models;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.ApiKeys.Services.Interfaces;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.Authentication;

/// <summary>
/// ASP.NET Core authentication handler for Merchello M2M Admin API keys (<c>X-Merchello-Api-Key</c>
/// or <c>Authorization: Bearer mk_*</c>) on <c>/umbraco/api/v*</c> endpoints.
/// Returns <see cref="AuthenticateResult.NoResult"/> when no API key credential is presented so
/// Umbraco Backoffice OpenIddict / cookie authentication is never disturbed.
/// </summary>
public sealed class CommerceApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ICommerceApiKeyService apiKeyService,
    IRateLimiter rateLimiter)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private const string VersionedApiPathPrefix = "/umbraco/api/v";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!IsVersionedMerchelloApiPath(Request.Path.Value))
        {
            return AuthenticateResult.NoResult();
        }

        // Fast path when CommerceApiKeyMiddleware already validated & rate-limited the key in PreRouting
        if (Context.Items.TryGetValue(CommerceApiKeyAuthenticationDefaults.AuthenticatedKeyItemKey, out var stashedObj) &&
            stashedObj is CommerceApiKey stashedKey)
        {
            var principal = CommerceApiKeyPrincipalHelper.CreatePrincipal(stashedKey);
            return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
        }

        if (!TryExtractApiKey(Request, out var rawKey))
        {
            return AuthenticateResult.NoResult();
        }

        var remoteIp = Context.Connection.RemoteIpAddress?.ToString();
        var authenticatedKey = await apiKeyService.AuthenticateAsync(rawKey!, remoteIp, Context.RequestAborted);
        if (authenticatedKey == null)
        {
            return AuthenticateResult.Fail("Invalid, expired, or revoked API key.");
        }

        var rateLimitKey = $"commerce-api-key:{authenticatedKey.Id:N}";
        var rateLimitResult = rateLimiter.TryAcquire(
            rateLimitKey,
            Math.Max(1, authenticatedKey.RateLimitPerMinute),
            TimeSpan.FromMinutes(1));

        var remaining = Math.Max(0, authenticatedKey.RateLimitPerMinute - rateLimitResult.CurrentCount);
        Response.Headers["X-RateLimit-Limit"] = authenticatedKey.RateLimitPerMinute.ToString(CultureInfo.InvariantCulture);
        Response.Headers["X-RateLimit-Remaining"] = remaining.ToString(CultureInfo.InvariantCulture);

        if (!rateLimitResult.IsAllowed)
        {
            var retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((rateLimitResult.RetryAfter ?? TimeSpan.FromMinutes(1)).TotalSeconds));
            Context.Items[CommerceApiKeyAuthenticationDefaults.RateLimitExceededItemKey] = retryAfterSeconds;
            return AuthenticateResult.Fail("API key rate limit exceeded.");
        }

        Context.Items[CommerceApiKeyAuthenticationDefaults.AuthenticatedKeyItemKey] = authenticatedKey;
        var ticketPrincipal = CommerceApiKeyPrincipalHelper.CreatePrincipal(authenticatedKey);
        return AuthenticateResult.Success(new AuthenticationTicket(ticketPrincipal, Scheme.Name));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (Response.HasStarted)
        {
            return;
        }

        if (Context.Items.TryGetValue(CommerceApiKeyAuthenticationDefaults.RateLimitExceededItemKey, out var retryObj) &&
            retryObj is int retryAfterSeconds)
        {
            Response.StatusCode = StatusCodes.Status429TooManyRequests;
            Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            Response.ContentType = "application/json";
            await Response.WriteAsync(
                """{"error":"API key rate limit exceeded. Retry after the indicated window."}""",
                Context.RequestAborted);
            return;
        }

        if (TryExtractApiKey(Request, out _))
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            Response.ContentType = "application/json";
            await Response.WriteAsync(
                """{"error":"Invalid, expired, or revoked Merchello API key."}""",
                Context.RequestAborted);
        }
    }

    internal static bool IsVersionedMerchelloApiPath(string? path)
    {
        if (string.IsNullOrEmpty(path) ||
            path.Length <= VersionedApiPathPrefix.Length ||
            !path.StartsWith(VersionedApiPathPrefix, StringComparison.OrdinalIgnoreCase) ||
            !char.IsAsciiDigit(path[VersionedApiPathPrefix.Length]))
        {
            return false;
        }

        return true;
    }

    internal static bool TryExtractApiKey(HttpRequest request, out string? rawKey)
    {
        rawKey = null;

        var headerKey = request.Headers[CommerceApiKeyAuthenticationDefaults.HeaderName].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(headerKey))
        {
            rawKey = headerKey.Trim();
            return true;
        }

        var authHeader = request.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(authHeader) &&
            authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = authHeader["Bearer ".Length..].Trim();
            if (token.StartsWith(CommerceApiKeyAuthenticationDefaults.AnyKeyPrefix, StringComparison.Ordinal))
            {
                rawKey = token;
                return true;
            }
        }

        return false;
    }
}
