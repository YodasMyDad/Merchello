using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Merchello.Middleware;

/// <summary>
/// Pre-routing readiness gate that prevents incoming storefront and API requests from hitting
/// half-migrated Merchello tables if a migration is actively executing (for example during an
/// in-process restart after the Umbraco web installer). Waits briefly for the migration to finish
/// and returns a clean 503 Service Unavailable with Retry-After instead of leaking raw database errors.
/// </summary>
public class MerchelloMigrationReadinessMiddleware
{
    private static readonly TimeSpan DefaultWaitTimeout = TimeSpan.FromSeconds(15);

    private readonly RequestDelegate _next;
    private readonly IMerchelloStartupState _startupState;
    private readonly ILogger<MerchelloMigrationReadinessMiddleware> _logger;
    private readonly TimeSpan _waitTimeout;

    public MerchelloMigrationReadinessMiddleware(
        RequestDelegate next,
        IMerchelloStartupState startupState,
        ILogger<MerchelloMigrationReadinessMiddleware> logger)
        : this(next, startupState, logger, DefaultWaitTimeout)
    {
    }

    internal MerchelloMigrationReadinessMiddleware(
        RequestDelegate next,
        IMerchelloStartupState startupState,
        ILogger<MerchelloMigrationReadinessMiddleware> logger,
        TimeSpan waitTimeout)
    {
        _next = next;
        _startupState = startupState;
        _logger = logger;
        _waitTimeout = waitTimeout > TimeSpan.Zero ? waitTimeout : DefaultWaitTimeout;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // Fast path: single volatile read with zero allocations once migrations have finished.
        if (!_startupState.IsMigrating)
        {
            await _next(context);
            return;
        }

        var path = context.Request.Path.Value ?? string.Empty;
        if (ShouldBypass(path))
        {
            await _next(context);
            return;
        }

        _logger.LogDebug("Holding request {Path} briefly while Merchello database migrations complete.", path);

        var ready = await _startupState.WaitForMigrationAsync(_waitTimeout, context.RequestAborted);
        if (ready)
        {
            await _next(context);
            return;
        }

        _logger.LogWarning(
            "Returning 503 Service Unavailable for {Path} because Merchello database migrations are still in progress after {TimeoutSeconds:F0}s.",
            path,
            _waitTimeout.TotalSeconds);

        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers["Retry-After"] = "5";
            context.Response.Headers["Cache-Control"] = "no-store";

            if (IsApiRequest(context, path))
            {
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(
                    """{"error":"Store startup migrations are still running. Please retry shortly."}""",
                    context.RequestAborted);
            }
            else
            {
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync(
                    "Store is starting up. Please retry in a moment.",
                    context.RequestAborted);
            }
        }
    }

    private static bool ShouldBypass(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        return path.StartsWith("/install", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/umbraco/install", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/umbraco/management/api/v1/install", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/App_Plugins/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/media/", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".css", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".map", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".woff", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".woff2", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsApiRequest(HttpContext context, string path)
    {
        if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/umbraco/api/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/umbraco/merchello/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/merchello/mcp", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var accept = context.Request.Headers.Accept.ToString();
        return accept.Contains("application/json", StringComparison.OrdinalIgnoreCase);
    }
}
