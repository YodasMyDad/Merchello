using System.Diagnostics;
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
                payloadBytes = [];
                if (!string.IsNullOrEmpty(delivery.RequestBody))
                {
                    var dict = JsonSerializer.Deserialize<Dictionary<string, object>>(delivery.RequestBody);
                    if (dict != null)
                    {
                        var formContent = new FormUrlEncodedContent(
                            dict.Select(kvp => new KeyValuePair<string, string>(
                                kvp.Key,
                                kvp.Value.UnwrapJsonElement()?.ToString() ?? string.Empty)));
                        payloadBytes = await formContent.ReadAsByteArrayAsync(timeoutCts.Token);
                        request.Content = formContent;
                    }
                }
            }

            // Add standard headers
            request.Headers.Add("X-Merchello-Topic", delivery.Topic);
            request.Headers.Add("X-Merchello-Delivery-Id", delivery.Id.ToString());
            request.Headers.Add("X-Merchello-Timestamp", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
            request.Headers.Add("User-Agent", "Merchello-Webhooks/1.0");

            // Add signature over the exact transmitted payload bytes
            AddSignature(request, payloadBytes, subscription);

            // Add custom headers
            foreach (var header in subscription.Headers)
            {
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            logger.LogDebug("Sending webhook to {Url} for topic {Topic}", subscription.TargetUrl, delivery.Topic);

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            stopwatch.Stop();

            var responseBody = await ReadBoundedResponseBodyAsync(response.Content, timeoutCts.Token);
            var responseHeadersJson = SerializeHeaders(response.Headers);

            logger.LogDebug(
                "Webhook response from {Url}: {StatusCode} in {Duration}ms",
                subscription.TargetUrl,
                (int)response.StatusCode,
                stopwatch.ElapsedMilliseconds);

            return new OutboundDeliveryResult
            {
                Success = response.IsSuccessStatusCode,
                StatusCode = (int)response.StatusCode,
                ResponseBody = responseBody,
                ResponseHeaders = responseHeadersJson,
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
        request.Headers.Add("User-Agent", "Merchello-Webhooks/1.0");

        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            stopwatch.Stop();

            var responseBody = await ReadBoundedResponseBodyAsync(response.Content, timeoutCts.Token);

            return new OutboundDeliveryResult
            {
                Success = response.IsSuccessStatusCode,
                StatusCode = (int)response.StatusCode,
                ResponseBody = responseBody,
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

    private static void AddSignature(HttpRequestMessage request, byte[] payloadBytes, WebhookSubscription subscription)
    {
        if (subscription.AuthType == WebhookAuthType.None)
            return;

        switch (subscription.AuthType)
        {
            case WebhookAuthType.HmacSha256:
                var hmac256 = ComputeHmacSha256(payloadBytes, subscription.Secret ?? string.Empty);
                request.Headers.Add("X-Merchello-Hmac-SHA256", hmac256);
                break;

            case WebhookAuthType.HmacSha512:
                var hmac512 = ComputeHmacSha512(payloadBytes, subscription.Secret ?? string.Empty);
                request.Headers.Add("X-Merchello-Hmac-SHA512", hmac512);
                break;

            case WebhookAuthType.BearerToken:
                request.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", subscription.AuthHeaderValue);
                break;

            case WebhookAuthType.ApiKey:
                if (!string.IsNullOrEmpty(subscription.AuthHeaderValue))
                {
                    request.Headers.Add(
                        subscription.AuthHeaderName ?? "X-Api-Key",
                        subscription.AuthHeaderValue);
                }
                break;

            case WebhookAuthType.BasicAuth:
                var basicAuth = Convert.ToBase64String(
                    Encoding.UTF8.GetBytes(subscription.AuthHeaderValue ?? ""));
                request.Headers.Authorization =
                    new AuthenticationHeaderValue("Basic", basicAuth);
                break;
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

    private static string SerializeHeaders(HttpHeaders headers)
    {
        var dict = headers.ToDictionary(
            h => h.Key,
            h => string.Join(", ", h.Value));

        return JsonSerializer.Serialize(dict);
    }
}
