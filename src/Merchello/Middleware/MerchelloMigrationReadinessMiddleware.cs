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

        await ServiceUnavailableResponse.WriteAsync(
            context,
            "Store startup migrations are still running. Please retry shortly.",
            "Store is starting up. Please retry in a moment.");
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
            || StaticFileRequest.IsStaticFilePath(path);
    }
}
