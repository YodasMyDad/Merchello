using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Security;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Models.Enums;
using Merchello.Core.Webhooks.Services.Interfaces;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Webhooks.Services;

/// <summary>
/// Handles HTTP delivery of webhooks with signing and authentication.
/// </summary>
public class WebhookDispatcher(
    IHttpClientFactory httpClientFactory,
    ILogger<WebhookDispatcher> logger) : IWebhookDispatcher
{
    private const int MaxResponseBodyBytes = 10_000;
    private const int MaxRetryAfterSeconds = 14_400;
    private const string RedactedValue = "[REDACTED]";

    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host",
        "Content-Length",
        "Transfer-Encoding",
        "Connection",
        "Keep-Alive",
        "Proxy-Authorization",
        "TE",
        "Trailer",
        "Upgrade",
        "Content-Type",
        "X-Merchello-Topic",
        "X-Merchello-Delivery-Id",
        "X-Merchello-Timestamp",
        "X-Merchello-Hmac-SHA256",
        "X-Merchello-Hmac-SHA512"
    };

    public async Task<OutboundDeliveryResult> SendAsync(
        OutboundDelivery delivery,
        WebhookSubscription subscription,
        CancellationToken ct = default)
    {
        if (!UrlSecurityValidator.TryValidatePublicHttpUrl(
                subscription.TargetUrl,
                requireHttps: false,
                out _,
                out var urlError))
        {
            logger.LogWarning(
                "Blocked webhook delivery {DeliveryId} to disallowed URL {Url}: {Reason}",
                delivery.Id,
                subscription.TargetUrl,
                urlError);

            return new OutboundDeliveryResult
            {
                Success = false,
                ErrorMessage = $"Target URL is not allowed: {urlError}"
            };
        }

        var client = httpClientFactory.CreateClient("Webhooks");
        var timeoutSeconds = Math.Max(1, subscription.TimeoutSeconds);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        var stopwatch = Stopwatch.StartNew();
        string? capturedRequestHeaders = null;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, subscription.TargetUrl);
            byte[] payloadBytes;

            if (subscription.Format == WebhookFormat.Json)
            {
                var body = delivery.RequestBody ?? string.Empty;
                payloadBytes = Encoding.UTF8.GetBytes(body);
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }
            else
            {
                // Form URL encoded: sign the exact serialized form bytes that will be transmitted
                var formPairs = new List<KeyValuePair<string, string>>();
                if (!string.IsNullOrEmpty(delivery.RequestBody))
                {
                    var dict = JsonSerializer.Deserialize<Dictionary<string, object>>(delivery.RequestBody);
                    if (dict != null)
                    {
                        formPairs.AddRange(dict.Select(kvp => new KeyValuePair<string, string>(
                            kvp.Key,
                            kvp.Value.UnwrapJsonElement()?.ToString() ?? string.Empty)));
                    }
                }

                var formContent = new FormUrlEncodedContent(formPairs);
                payloadBytes = await formContent.ReadAsByteArrayAsync(timeoutCts.Token);
                request.Content = formContent;
            }

            // Add standard headers
            request.Headers.Add("X-Merchello-Topic", delivery.Topic);
            request.Headers.Add("X-Merchello-Delivery-Id", delivery.Id.ToString());
            request.Headers.Add("X-Merchello-Timestamp", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
            request.Headers.Add("User-Agent", "Merchello-Webhooks/1.0");

            // Add signature / auth over the exact transmitted payload bytes
            if (!TryAddAuthentication(request, payloadBytes, subscription, out var authError, out var sensitiveAuthHeader))
            {
                stopwatch.Stop();
                logger.LogWarning(
                    "Webhook delivery {DeliveryId} aborted due to authentication configuration error: {Error}",
                    delivery.Id,
                    authError);

                return new OutboundDeliveryResult
                {
                    Success = false,
                    ErrorMessage = authError,
                    DurationMs = (int)stopwatch.ElapsedMilliseconds
                };
            }

            // Add custom headers (preventing override of standard/security headers and CRLF injection)
            var redactedCustomHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in subscription.Headers)
            {
                var key = header.Key?.Trim();
                if (string.IsNullOrEmpty(key) ||
                    !IsValidHeaderName(key) ||
                    IsReservedHeader(key) ||
                    ContainsUnsafeHeaderValueChars(header.Value) ||
                    (sensitiveAuthHeader != null && string.Equals(key, sensitiveAuthHeader, StringComparison.OrdinalIgnoreCase)))
                {
                    logger.LogWarning(
                        "Skipping invalid or reserved custom header '{HeaderName}' on subscription {SubscriptionId}",
                        header.Key,
                        subscription.Id);
                    continue;
                }

                request.Headers.TryAddWithoutValidation(key, header.Value);
                redactedCustomHeaders.Add(key);
            }

            capturedRequestHeaders = SerializeRedactedRequestHeaders(request, sensitiveAuthHeader, redactedCustomHeaders);

            logger.LogDebug("Sending webhook to {Url} for topic {Topic}", subscription.TargetUrl, delivery.Topic);

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            stopwatch.Stop();

            var responseBody = await ReadBoundedResponseBodyAsync(response.Content, timeoutCts.Token);
            var responseHeadersJson = SerializeCombinedHeaders(response.Headers, response.Content.Headers);
            var statusCode = (int)response.StatusCode;
            var errorMessage = response.IsSuccessStatusCode
                ? null
                : FormatHttpErrorMessage(statusCode, response.ReasonPhrase);
            var retryAfterSeconds = !response.IsSuccessStatusCode && statusCode is 429 or 503
                ? ParseRetryAfterSeconds(response.Headers.RetryAfter)
                : null;

            logger.LogDebug(
                "Webhook response from {Url}: {StatusCode} in {Duration}ms",
                subscription.TargetUrl,
                statusCode,
                stopwatch.ElapsedMilliseconds);

            return new OutboundDeliveryResult
            {
                Success = response.IsSuccessStatusCode,
                StatusCode = statusCode,
                RequestHeaders = capturedRequestHeaders,
                ResponseBody = responseBody,
                ResponseHeaders = responseHeadersJson,
                ErrorMessage = errorMessage,
                RetryAfterSeconds = retryAfterSeconds,
                DurationMs = (int)stopwatch.ElapsedMilliseconds
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            stopwatch.Stop();
            logger.LogDebug("Webhook delivery to {Url} was canceled after {Duration}ms", subscription.TargetUrl, stopwatch.ElapsedMilliseconds);

            return new OutboundDeliveryResult
            {
                Success = false,
                RequestHeaders = capturedRequestHeaders,
                ErrorMessage = "Request canceled",
                DurationMs = (int)stopwatch.ElapsedMilliseconds
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            stopwatch.Stop();
            logger.LogWarning("Webhook to {Url} timed out after {Duration}ms", subscription.TargetUrl, stopwatch.ElapsedMilliseconds);

            return new OutboundDeliveryResult
            {
                Success = false,
                RequestHeaders = capturedRequestHeaders,
                ErrorMessage = "Request timed out",
                DurationMs = (int)stopwatch.ElapsedMilliseconds
            };
        }
        catch (HttpRequestException ex)
        {
            stopwatch.Stop();
            logger.LogWarning(ex, "Webhook to {Url} failed: {Message}", subscription.TargetUrl, ex.Message);

            return new OutboundDeliveryResult
            {
                Success = false,
                RequestHeaders = capturedRequestHeaders,
                ErrorMessage = ex.Message,
                DurationMs = (int)stopwatch.ElapsedMilliseconds
            };
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            logger.LogError(ex, "Unexpected error sending webhook to {Url}", subscription.TargetUrl);

            return new OutboundDeliveryResult
            {
                Success = false,
                RequestHeaders = capturedRequestHeaders,
                ErrorMessage = ex.Message,
                DurationMs = (int)stopwatch.ElapsedMilliseconds
            };
        }
    }

    public async Task<OutboundDeliveryResult> PingAsync(string url, CancellationToken ct = default)
    {
        if (!UrlSecurityValidator.TryValidatePublicHttpUrl(url, requireHttps: false, out _, out var urlError))
        {
            return new OutboundDeliveryResult
            {
                Success = false,
                ErrorMessage = $"Target URL is not allowed: {urlError}"
            };
        }

        var client = httpClientFactory.CreateClient("Webhooks");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent(
            JsonSerializer.Serialize(new { ping = true, timestamp = DateTime.UtcNow }),
            Encoding.UTF8,
            "application/json");

        request.Headers.Add("X-Merchello-Topic", "ping");
        request.Headers.Add("X-Merchello-Timestamp", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        request.Headers.Add("User-Agent", "Merchello-Webhooks/1.0");

        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            stopwatch.Stop();

            var responseBody = await ReadBoundedResponseBodyAsync(response.Content, timeoutCts.Token);
            var statusCode = (int)response.StatusCode;

            return new OutboundDeliveryResult
            {
                Success = response.IsSuccessStatusCode,
                StatusCode = statusCode,
                ResponseBody = responseBody,
                ResponseHeaders = SerializeCombinedHeaders(response.Headers, response.Content.Headers),
                ErrorMessage = response.IsSuccessStatusCode
                    ? null
                    : FormatHttpErrorMessage(statusCode, response.ReasonPhrase),
                DurationMs = (int)stopwatch.ElapsedMilliseconds
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            stopwatch.Stop();
            return new OutboundDeliveryResult
            {
                Success = false,
                ErrorMessage = "Request canceled",
                DurationMs = (int)stopwatch.ElapsedMilliseconds
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            stopwatch.Stop();
            return new OutboundDeliveryResult
            {
                Success = false,
                ErrorMessage = "Request timed out",
                DurationMs = (int)stopwatch.ElapsedMilliseconds
            };
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return new OutboundDeliveryResult
            {
                Success = false,
                ErrorMessage = ex.Message,
                DurationMs = (int)stopwatch.ElapsedMilliseconds
            };
        }
    }

    internal static bool IsReservedHeader(string headerName) =>
        ReservedHeaders.Contains(headerName);

    internal static bool IsValidHeaderName(string? headerName)
    {
        if (string.IsNullOrWhiteSpace(headerName))
        {
            return false;
        }

        // RFC 9110 HTTP token characters
        foreach (var ch in headerName)
        {
            var isAlphaNum = (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9');
            var isTokenSymbol = ch is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';
            if (!isAlphaNum && !isTokenSymbol)
            {
                return false;
            }
        }

        return true;
    }

    internal static bool ContainsUnsafeHeaderValueChars(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (ch is '\r' or '\n' or '\0')
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryAddAuthentication(
        HttpRequestMessage request,
        byte[] payloadBytes,
        WebhookSubscription subscription,
        out string? error,
        out string? sensitiveAuthHeader)
    {
        error = null;
        sensitiveAuthHeader = null;

        switch (subscription.AuthType)
        {
            case WebhookAuthType.None:
                return true;

            case WebhookAuthType.HmacSha256:
                if (string.IsNullOrEmpty(subscription.Secret))
                {
                    error = "Webhook signing secret is missing or could not be decrypted. Regenerate the subscription secret.";
                    return false;
                }

                var hmac256 = ComputeHmacSha256(payloadBytes, subscription.Secret);
                request.Headers.Add("X-Merchello-Hmac-SHA256", hmac256);
                return true;

            case WebhookAuthType.HmacSha512:
                if (string.IsNullOrEmpty(subscription.Secret))
                {
                    error = "Webhook signing secret is missing or could not be decrypted. Regenerate the subscription secret.";
                    return false;
                }

                var hmac512 = ComputeHmacSha512(payloadBytes, subscription.Secret);
                request.Headers.Add("X-Merchello-Hmac-SHA512", hmac512);
                return true;

            case WebhookAuthType.BearerToken:
                var bearerToken = subscription.AuthHeaderValue?.Trim();
                if (string.IsNullOrEmpty(bearerToken))
                {
                    error = "Bearer token is missing or could not be decrypted. Update the subscription credentials.";
                    return false;
                }

                if (ContainsUnsafeHeaderValueChars(bearerToken))
                {
                    error = "Bearer token contains invalid control characters.";
                    return false;
                }

                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
                sensitiveAuthHeader = "Authorization";
                return true;

            case WebhookAuthType.ApiKey:
                var apiKeyValue = subscription.AuthHeaderValue;
                if (string.IsNullOrWhiteSpace(apiKeyValue))
                {
                    error = "API key value is missing or could not be decrypted. Update the subscription credentials.";
                    return false;
                }

                if (ContainsUnsafeHeaderValueChars(apiKeyValue))
                {
                    error = "API key value contains invalid control characters.";
                    return false;
                }

                var apiKeyHeaderName = string.IsNullOrWhiteSpace(subscription.AuthHeaderName)
                    ? "X-Api-Key"
                    : subscription.AuthHeaderName.Trim();

                if (!IsValidHeaderName(apiKeyHeaderName) || IsReservedHeader(apiKeyHeaderName))
                {
                    error = $"API key header name '{apiKeyHeaderName}' is invalid or reserved.";
                    return false;
                }

                request.Headers.TryAddWithoutValidation(apiKeyHeaderName, apiKeyValue);
                sensitiveAuthHeader = apiKeyHeaderName;
                return true;

            case WebhookAuthType.BasicAuth:
                if (string.IsNullOrWhiteSpace(subscription.AuthHeaderValue))
                {
                    error = "Basic auth credentials are missing or could not be decrypted. Update the subscription credentials.";
                    return false;
                }

                if (ContainsUnsafeHeaderValueChars(subscription.AuthHeaderValue))
                {
                    error = "Basic auth credentials contain invalid control characters.";
                    return false;
                }

                var basicAuth = Convert.ToBase64String(Encoding.UTF8.GetBytes(subscription.AuthHeaderValue));
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicAuth);
                sensitiveAuthHeader = "Authorization";
                return true;

            default:
                error = $"Unsupported authentication type: {subscription.AuthType}.";
                return false;
        }
    }

    private static string ComputeHmacSha256(byte[] data, string secret)
    {
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), data);
        return Convert.ToBase64String(hash);
    }

    private static string ComputeHmacSha512(byte[] data, string secret)
    {
        var hash = HMACSHA512.HashData(Encoding.UTF8.GetBytes(secret), data);
        return Convert.ToBase64String(hash);
    }

    private static string FormatHttpErrorMessage(int statusCode, string? reasonPhrase)
    {
        var baseMessage = string.IsNullOrWhiteSpace(reasonPhrase)
            ? $"HTTP {statusCode}"
            : $"HTTP {statusCode} {reasonPhrase.Trim()}";

        return statusCode is >= 300 and < 400
            ? $"{baseMessage} (redirects are not followed for security; update the target URL to the final destination)"
            : baseMessage;
    }

    private static int? ParseRetryAfterSeconds(RetryConditionHeaderValue? retryAfter)
    {
        if (retryAfter == null)
        {
            return null;
        }

        if (retryAfter.Delta.HasValue)
        {
            var deltaSeconds = (int)Math.Ceiling(retryAfter.Delta.Value.TotalSeconds);
            return deltaSeconds > 0 ? Math.Clamp(deltaSeconds, 1, MaxRetryAfterSeconds) : null;
        }

        if (retryAfter.Date.HasValue)
        {
            var secondsUntil = (int)Math.Ceiling((retryAfter.Date.Value - DateTimeOffset.UtcNow).TotalSeconds);
            return secondsUntil > 0 ? Math.Clamp(secondsUntil, 1, MaxRetryAfterSeconds) : null;
        }

        return null;
    }

    private static async Task<string> ReadBoundedResponseBodyAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxResponseBodyBytes];
        var totalRead = 0;

        while (totalRead < buffer.Length)
        {
            var bytesRead = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct);
            if (bytesRead == 0)
            {
                break;
            }

            totalRead += bytesRead;
        }

        return totalRead == 0 ? string.Empty : Encoding.UTF8.GetString(buffer, 0, totalRead);
    }

    private static string SerializeRedactedRequestHeaders(
        HttpRequestMessage request,
        string? sensitiveAuthHeader,
        HashSet<string> redactedCustomHeaders)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var header in request.Headers)
        {
            var isSensitive = string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase) ||
                              (sensitiveAuthHeader != null && string.Equals(header.Key, sensitiveAuthHeader, StringComparison.OrdinalIgnoreCase)) ||
                              redactedCustomHeaders.Contains(header.Key);

            dict[header.Key] = isSensitive ? RedactedValue : string.Join(", ", header.Value);
        }

        if (request.Content?.Headers != null)
        {
            foreach (var header in request.Content.Headers)
            {
                dict[header.Key] = string.Join(", ", header.Value);
            }
        }

        return JsonSerializer.Serialize(dict);
    }

    private static string SerializeCombinedHeaders(HttpHeaders primaryHeaders, HttpHeaders? secondaryHeaders)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var header in primaryHeaders)
        {
            dict[header.Key] = string.Join(", ", header.Value);
        }

        if (secondaryHeaders != null)
        {
            foreach (var header in secondaryHeaders)
            {
                dict[header.Key] = string.Join(", ", header.Value);
            }
        }

        return JsonSerializer.Serialize(dict);
    }
}
