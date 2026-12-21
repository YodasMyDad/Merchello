using System.Globalization;
using Merchello.Authentication;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.ApiKeys.Services.Interfaces;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Services;

namespace Merchello.Middleware;

/// <summary>
/// Pre-routing gate for M2M Admin API Key requests (<c>X-Merchello-Api-Key</c> or <c>Bearer mk_*</c>)
/// targeting <c>/umbraco/api/v*</c>. Validates credentials and enforces per-key rate limits cleanly
/// (emitting HTTP <c>401</c> / <c>429</c> + <c>Retry-After</c> before OpenIddict challenge handling)
/// and stashes the validated key in <see cref="HttpContext.Items"/> for <see cref="CommerceApiKeyAuthenticationHandler"/>
/// and <see cref="MerchelloStoreContextMiddleware"/>.
/// Completely bypasses normal Umbraco Backoffice and storefront requests with zero scoped DI overhead.
/// </summary>
public class CommerceApiKeyMiddleware(
    RequestDelegate next,
    IRuntimeState? runtimeState = null)
{
    private const int MaxInvalidAttemptsPerMinutePerIp = 30;

    public Task InvokeAsync(HttpContext context)
    {
        if (runtimeState is not null && runtimeState.Level != RuntimeLevel.Run)
        {
            return next(context);
        }

        if (!CommerceApiKeyAuthenticationHandler.IsVersionedMerchelloApiPath(context.Request.Path.Value) ||
            !CommerceApiKeyAuthenticationHandler.TryExtractApiKey(context.Request, out var rawKey))
        {
            return next(context);
        }

        var apiKeyService = context.RequestServices?.GetService<ICommerceApiKeyService>();
        var rateLimiter = context.RequestServices?.GetService<IRateLimiter>();
        return InvokeWithServicesAsync(context, rawKey!, apiKeyService, rateLimiter);
    }

    internal async Task InvokeWithServicesAsync(
        HttpContext context,
        string rawKey,
        ICommerceApiKeyService? apiKeyService,
        IRateLimiter? rateLimiter)
    {
        // Reject ambiguous dual-credential requests combining X-Merchello-Api-Key with a non-mk_ Bearer token.
        if (HasConflictingBearerAuthorizationHeader(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(
                """{"error":"Cannot combine X-Merchello-Api-Key with a separate Bearer authorization token."}""",
                context.RequestAborted);
            return;
        }

        if (apiKeyService == null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(
                """{"error":"Merchello API key authentication is unavailable."}""",
                context.RequestAborted);
            return;
        }

        var remoteIp = context.Connection.RemoteIpAddress?.ToString();
        var ipRateLimitBucket = $"commerce-api-key-auth-fail:{(string.IsNullOrWhiteSpace(remoteIp) ? "unknown" : remoteIp.Trim().ToLowerInvariant())}";

        // Pre-check brute-force throttle before hitting the database when this IP has already exceeded invalid-auth limits.
        if (rateLimiter != null)
        {
            var currentFailures = rateLimiter.GetCurrentCount(ipRateLimitBucket);
            if (currentFailures >= MaxInvalidAttemptsPerMinutePerIp)
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.Headers.RetryAfter = "60";
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(
                    """{"error":"Too many invalid API key attempts. Retry after 60 seconds."}""",
                    context.RequestAborted);
                return;
            }
        }

        var authenticatedKey = await apiKeyService.AuthenticateAsync(rawKey, remoteIp, context.RequestAborted);
        if (authenticatedKey == null)
        {
            if (rateLimiter != null)
            {
                var failCheck = rateLimiter.TryAcquire(ipRateLimitBucket, MaxInvalidAttemptsPerMinutePerIp, TimeSpan.FromMinutes(1));
                if (!failCheck.IsAllowed)
                {
                    var retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((failCheck.RetryAfter ?? TimeSpan.FromMinutes(1)).TotalSeconds));
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    context.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(
                        """{"error":"Too many invalid API key attempts. Retry after the indicated window."}""",
                        context.RequestAborted);
                    return;
                }
            }

            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(
                """{"error":"Invalid, expired, or revoked Merchello API key."}""",
                context.RequestAborted);
            return;
        }

        if (rateLimiter != null)
        {
            var limit = Math.Max(1, authenticatedKey.RateLimitPerMinute);
            var rateLimitKey = $"commerce-api-key:{authenticatedKey.Id:N}";
            var rateLimitResult = rateLimiter.TryAcquire(rateLimitKey, limit, TimeSpan.FromMinutes(1));
            var remaining = Math.Max(0, limit - rateLimitResult.CurrentCount);

            context.Response.Headers["X-RateLimit-Limit"] = limit.ToString(CultureInfo.InvariantCulture);
            context.Response.Headers["X-RateLimit-Remaining"] = remaining.ToString(CultureInfo.InvariantCulture);

            if (!rateLimitResult.IsAllowed)
            {
                var retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((rateLimitResult.RetryAfter ?? TimeSpan.FromMinutes(1)).TotalSeconds));
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(
                    """{"error":"API key rate limit exceeded. Retry after the indicated window."}""",
                    context.RequestAborted);
                return;
            }
        }

        context.Items[CommerceApiKeyAuthenticationDefaults.AuthenticatedKeyItemKey] = authenticatedKey;
        await next(context);
    }

    private static bool HasConflictingBearerAuthorizationHeader(HttpRequest request)
    {
        if (!request.Headers.TryGetValue(CommerceApiKeyAuthenticationDefaults.HeaderName, out var apiKeyValues) ||
            string.IsNullOrWhiteSpace(apiKeyValues.FirstOrDefault()))
        {
            return false;
        }

        if (!request.Headers.TryGetValue("Authorization", out var authValues))
        {
            return false;
        }

        var auth = authValues.FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(auth) || !auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var bearerToken = auth["Bearer ".Length..].Trim();
        return !string.IsNullOrEmpty(bearerToken) &&
               !bearerToken.StartsWith(CommerceApiKeyAuthenticationDefaults.AnyKeyPrefix, StringComparison.Ordinal);
    }
}
