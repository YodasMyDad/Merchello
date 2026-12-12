using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Api.Common.Attributes;

namespace Merchello.Controllers;

/// <summary>
/// Ingests client-side checkout log entries and writes them to ILogger.
/// Rate-limited, size-limited, always returns 204 (never reveals failures to client).
/// Entries are logged with source "Merchello.Checkout.Client" for easy filtering in Umbraco logs.
/// </summary>
[ApiController]
[Route("api/merchello/checkout")]
[ApiExplorerSettings(GroupName = Core.Constants.StorefrontApiName)]
[MapToApi(Core.Constants.StorefrontApiName)]
[AllowAnonymous]
public class CheckoutLogApiController(
    ILogger<CheckoutLogApiController> logger,
    IRateLimiter rateLimiter,
    IHttpContextAccessor httpContextAccessor) : ControllerBase
{
    private const int MaxEntriesPerBatch = 25;
    private const int MaxMessageLength = 500;
    private const int MaxFieldLength = 200;

    private static readonly HashSet<string> ValidCategories =
    [
        "payment", "shipping", "address", "validation",
        "api", "adapter", "init", "general"
    ];

    /// <summary>
    /// Accepts batched client-side checkout log entries.
    /// Always returns 204 regardless of outcome - never reveals failures or rate limiting.
    /// </summary>
    [HttpPost("log")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [RequestSizeLimit(32_768)]
    public IActionResult IngestLogs([FromBody] CheckoutLogBatchDto? batch)
    {
        try
        {
            // Rate limit: 20 requests per minute per IP
            var ip = httpContextAccessor.HttpContext?.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var rateLimitKey = $"checkout-log:{ip}";
            var result = rateLimiter.TryAcquire(rateLimitKey, maxAttempts: 20, window: TimeSpan.FromMinutes(1));
            if (!result.IsAllowed)
                return NoContent();

            if (batch?.Entries is null || batch.Entries.Count == 0)
                return NoContent();

            foreach (var entry in batch.Entries.Take(MaxEntriesPerBatch))
            {
                var sanitizedMessage = SanitizeField(entry.Message, MaxMessageLength);
                var category = SanitizeCategory(entry.Category);
                var clientLevel = SanitizeClientLevel(entry.Level);
                var level = MapLogLevel(clientLevel);

                logger.Log(level,
                    "Client checkout [{Category}] (ClientLevel={ClientLevel}): {Message} | Step={CheckoutStep} ErrorCode={ErrorCode} Path={Path} ClientSessionId={ClientSessionId} UA={UserAgent}",
                    category,
                    clientLevel,
                    sanitizedMessage,
                    SanitizeField(entry.CheckoutStep, 50) ?? "unknown",
                    SanitizeField(entry.ErrorCode, 100) ?? "none",
                    SanitizeField(entry.Url, MaxFieldLength) ?? "unknown",
                    SanitizeField(entry.SessionId, 50) ?? "none",
                    SanitizeField(entry.UserAgent, MaxFieldLength) ?? "unknown");
            }
        }
        catch (Exception ex)
        {
            // Log ingestion must never fail visibly - silently log the error internally
            logger.LogDebug(ex, "Failed to process client checkout log batch");
        }

        return NoContent();
    }

    private static string SanitizeClientLevel(string? level) => level?.Trim().ToLowerInvariant() switch
    {
        "debug" => "debug",
        "info" => "info",
        "warning" => "warning",
        "error" => "error",
        "critical" => "critical",
        _ => "warning"
    };

    private static LogLevel MapLogLevel(string clientLevel) => clientLevel switch
    {
        "debug" => LogLevel.Debug,
        "info" => LogLevel.Information,
        _ => LogLevel.Warning
    };

    private static string SanitizeCategory(string? category) =>
        category != null && ValidCategories.Contains(category) ? category : "general";

    private static string? SanitizeField(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        var buffer = new char[Math.Min(value.Length, maxLength)];
        var length = 0;
        foreach (var ch in value)
        {
            if (length >= maxLength)
            {
                break;
            }

            if (ch is '\r' or '\n' or '\t')
            {
                buffer[length++] = ' ';
            }
            else if (!char.IsControl(ch))
            {
                buffer[length++] = ch;
            }
        }

        return length > 0 ? new string(buffer, 0, length) : null;
    }
}
