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
        var authenticatedKey = await apiKeyService.AuthenticateAsync(rawKey, remoteIp, context.RequestAborted);
        if (authenticatedKey == null)
        {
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
}
