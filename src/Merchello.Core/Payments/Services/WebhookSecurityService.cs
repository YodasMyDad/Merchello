using System.Collections.Concurrent;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Implementation of webhook security service providing rate limiting,
/// idempotency tracking, and audit logging for payment webhooks.
///
/// Deduplication uses the Payment table (WebhookEventId column) for reliable,
/// distributed tracking that survives restarts.
///
/// Note: Timestamp/replay attack prevention is handled by each provider's
/// ValidateWebhookAsync method, as signature validation inherently includes
/// timestamp verification (e.g., Stripe's HMAC includes timestamp in signature).
/// </summary>
public class WebhookSecurityService(
    IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
    IRateLimiter rateLimiter,
    ILogger<WebhookSecurityService> logger,
    IStoreContext? storeContext = null) : IWebhookSecurityService
{
    /// <summary>
    /// Maximum webhook requests per provider per IP per minute.
    /// </summary>
    private const int MaxWebhooksPerMinute = 60;

    /// <summary>
    /// Rate limit window duration.
    /// </summary>
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Duration to hold processing marker (5 minutes max for webhook processing).
    /// </summary>
    private static readonly TimeSpan ProcessingMarkerTtl = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Retention duration for processed non-payment-row webhook event markers (24 hours)
    /// so replayed disputes, failures, cancellations, and subscription events are deduplicated.
    /// </summary>
    private static readonly TimeSpan ProcessedMarkerTtl = TimeSpan.FromHours(24);

    /// <summary>
    /// Bounded upper cap on in-memory processed event markers to prevent unbounded memory growth.
    /// </summary>
    private const int MaxProcessedMarkers = 50_000;

    /// <summary>
    /// Minimum interval between periodic scans to clean up expired processing markers.
    /// </summary>
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// UTC ticks of the last expired-marker cleanup scan.
    /// </summary>
    private static long _lastCleanupTicks;

    /// <summary>
    /// Concurrent set for webhook processing markers - provides atomic TryAdd.
    /// Used to prevent duplicate processing of webhooks with the same event ID
    /// while processing is in-flight (before the Payment record is created).
    /// </summary>
    private static readonly ConcurrentDictionary<string, DateTime> _processingMarkers = new();

    /// <summary>
    /// Bounded TTL marker set for successfully processed webhook events, closing replay gaps
    /// for event types that do not insert a Payment row (disputes, failures, cancellations, subscriptions).
    /// </summary>
    private static readonly ConcurrentDictionary<string, DateTime> _processedMarkers = new();

    /// <inheritdoc />
    public bool IsRateLimited(string providerAlias, string? remoteIpAddress)
    {
        if (string.IsNullOrEmpty(remoteIpAddress))
        {
            return false;
        }

        var rateLimitKey = $"webhook_rate_{providerAlias}_{remoteIpAddress}";
        var result = rateLimiter.TryAcquire(rateLimitKey, MaxWebhooksPerMinute, RateLimitWindow);

        if (!result.IsAllowed)
        {
            logger.LogWarning(
                "Webhook rate limit exceeded for provider {Provider} from IP {IP}. Count: {Count}",
                providerAlias, remoteIpAddress, result.CurrentCount);
            return true;
        }

        return false;
    }

    /// <inheritdoc />
    public void LogSecurityEvent(
        WebhookSecurityEventType eventType,
        string providerAlias,
        string details,
        string? remoteIpAddress = null)
    {
        var logLevel = eventType switch
        {
            WebhookSecurityEventType.SignatureValidationFailed => LogLevel.Warning,
            WebhookSecurityEventType.RateLimited => LogLevel.Warning,
            WebhookSecurityEventType.DuplicateWebhook => LogLevel.Information,
            WebhookSecurityEventType.ProcessedSuccessfully => LogLevel.Information,
            WebhookSecurityEventType.ProcessingFailed => LogLevel.Error,
            _ => LogLevel.Information
        };

        logger.Log(
            logLevel,
            "Webhook security event: {EventType} for provider {Provider}. Details: {Details}. IP: {IP}",
            eventType,
            providerAlias,
            details,
            remoteIpAddress ?? "unknown");
    }

    /// <inheritdoc />
    /// <remarks>
    /// Checks if a Payment with this WebhookEventId exists in the database.
    /// This provides reliable, distributed deduplication that survives restarts.
    /// </remarks>
    public async Task<bool> HasBeenProcessedAsync(string providerAlias, string webhookEventId, CancellationToken ct = default)
    {
        var processedKey = BuildProcessedMarkerKey(providerAlias, webhookEventId);
        var now = DateTime.UtcNow;
        if (_processedMarkers.TryGetValue(processedKey, out var processedExpiry))
        {
            if (now < processedExpiry)
            {
                return true;
            }

            _processedMarkers.TryRemove(new KeyValuePair<string, DateTime>(processedKey, processedExpiry));
        }

        using var scope = scopeProvider.CreateScope();
        var exists = await scope.ExecuteWithContextAsync(async db =>
            await db.Payments.AnyAsync(
                p => p.PaymentProviderAlias == providerAlias && p.WebhookEventId == webhookEventId,
                ct));
        scope.Complete();
        return exists;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Uses in-memory markers for in-flight request coordination.
    /// The permanent record is the Payment.WebhookEventId column.
    /// </remarks>
    public async Task<bool> TryMarkAsProcessingAsync(string providerAlias, string webhookEventId, CancellationToken ct = default)
    {
        // First check if already permanently processed in database
        if (await HasBeenProcessedAsync(providerAlias, webhookEventId, ct))
        {
            logger.LogInformation(
                "Webhook {EventId} for provider {Provider} has already been processed",
                webhookEventId, providerAlias);
            return false;
        }

        var markerKey = BuildProcessingMarkerKey(providerAlias, webhookEventId);
        var now = DateTime.UtcNow;
        var expiry = now.Add(ProcessingMarkerTtl);

        // Clean up any expired markers
        CleanupExpiredMarkers(now);

        // Atomic TryAdd - returns true only if this thread successfully added the marker
        if (_processingMarkers.TryAdd(markerKey, expiry))
        {
            return true;
        }

        // Key exists - check if it's expired
        if (_processingMarkers.TryGetValue(markerKey, out var existingExpiry) && now >= existingExpiry)
        {
            // Marker expired - try to update it
            if (_processingMarkers.TryUpdate(markerKey, expiry, existingExpiry))
            {
                return true;
            }
        }

        logger.LogInformation(
            "Webhook {EventId} for provider {Provider} is already being processed",
            webhookEventId, providerAlias);

        return false;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Records a bounded 24-hour processed marker (covering non-payment-row webhook events such as
    /// disputes, failures, cancellations, and subscription updates) and clears the in-flight marker.
    /// </remarks>
    public void MarkAsProcessed(string providerAlias, string webhookEventId)
    {
        var now = DateTime.UtcNow;
        CleanupExpiredMarkers(now);

        if (_processedMarkers.Count >= MaxProcessedMarkers)
        {
            EvictExpiredOrOldestProcessedMarkers(now);
        }

        var processedKey = BuildProcessedMarkerKey(providerAlias, webhookEventId);
        _processedMarkers[processedKey] = now.Add(ProcessedMarkerTtl);

        ClearProcessingMarker(providerAlias, webhookEventId);
    }

    private string ResolveStoreScopeSegment() =>
        storeContext != null && !storeContext.IsAllStoresScope && storeContext.CurrentStoreId != Guid.Empty
            ? storeContext.CurrentStoreId.ToString("N")
            : "global";

    private string BuildProcessingMarkerKey(string providerAlias, string webhookEventId) =>
        $"webhook_processing_{ResolveStoreScopeSegment()}_{providerAlias}_{webhookEventId}";

    private string BuildProcessedMarkerKey(string providerAlias, string webhookEventId) =>
        $"webhook_processed_{ResolveStoreScopeSegment()}_{providerAlias}_{webhookEventId}";

    private static void EvictExpiredOrOldestProcessedMarkers(DateTime now)
    {
        var removed = 0;
        foreach (var kvp in _processedMarkers)
        {
            if (now >= kvp.Value && _processedMarkers.TryRemove(new KeyValuePair<string, DateTime>(kvp.Key, kvp.Value)))
            {
                removed++;
            }
        }

        if (_processedMarkers.Count < MaxProcessedMarkers)
        {
            return;
        }

        // Evict oldest 10% when saturated by active markers
        var targetEvict = Math.Max(1, MaxProcessedMarkers / 10);
        foreach (var oldest in _processedMarkers.OrderBy(k => k.Value).Take(targetEvict).ToList())
        {
            _processedMarkers.TryRemove(new KeyValuePair<string, DateTime>(oldest.Key, oldest.Value));
        }
    }

    /// <inheritdoc />
    public void ClearProcessingMarker(string providerAlias, string webhookEventId)
    {
        var markerKey = BuildProcessingMarkerKey(providerAlias, webhookEventId);
        _processingMarkers.TryRemove(markerKey, out _);
    }

    /// <summary>
    /// Periodically removes expired processing markers using atomic value-checked removal
    /// so active or concurrently refreshed markers are never removed.
    /// </summary>
    private static void CleanupExpiredMarkers(DateTime now)
    {
        var nowTicks = now.Ticks;
        var lastTicks = Interlocked.Read(ref _lastCleanupTicks);
        if (nowTicks - lastTicks < CleanupInterval.Ticks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastCleanupTicks, nowTicks, lastTicks) != lastTicks)
        {
            return;
        }

        foreach (var kvp in _processingMarkers)
        {
            if (now >= kvp.Value)
            {
                _processingMarkers.TryRemove(new KeyValuePair<string, DateTime>(kvp.Key, kvp.Value));
            }
        }

        foreach (var kvp in _processedMarkers)
        {
            if (now >= kvp.Value)
            {
                _processedMarkers.TryRemove(new KeyValuePair<string, DateTime>(kvp.Key, kvp.Value));
            }
        }
    }
}
