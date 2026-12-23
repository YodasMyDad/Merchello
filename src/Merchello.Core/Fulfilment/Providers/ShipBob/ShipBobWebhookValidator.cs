using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;

namespace Merchello.Core.Fulfilment.Providers.ShipBob;

/// <summary>
/// Validates ShipBob webhook signatures using HMAC-SHA256.
/// </summary>
public sealed class ShipBobWebhookValidator
{
    /// <summary>
    /// Header containing the base64 signatures, separated by spaces (format: v1,{base64-signature}).
    /// </summary>
    public const string SignatureHeader = "webhook-signature";

    /// <summary>
    /// Header containing the Unix timestamp.
    /// </summary>
    public const string TimestampHeader = "webhook-timestamp";

    /// <summary>
    /// Header containing the unique message ID (for deduplication).
    /// </summary>
    public const string MessageIdHeader = "webhook-id";

    /// <summary>
    /// Maximum age/skew of timestamp in seconds before rejection (5 minutes). ShipBob documents no limit. This is the
    /// usual one for the Standard Webhooks format it uses, where every retry gets a new timestamp.
    /// </summary>
    public const int MaxTimestampAgeSeconds = 300;

    /// <summary>
    /// Validates the webhook request signature and timestamp.
    /// </summary>
    /// <param name="request">The incoming HTTP request.</param>
    /// <param name="body">The raw request body as string.</param>
    /// <param name="webhookSecret">The webhook signing secret.</param>
    /// <returns>Validation result with message ID for deduplication.</returns>
    public ShipBobWebhookValidationResult Validate(HttpRequest request, string body, string webhookSecret)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(body);

        var signatureHeader = GetHeaderValue(request, SignatureHeader);
        var timestampHeader = GetHeaderValue(request, TimestampHeader);
        var messageId = GetHeaderValue(request, MessageIdHeader);

        return ValidateCore(signatureHeader, timestampHeader, messageId, body, webhookSecret);
    }

    /// <summary>
    /// Validates the webhook request signature and timestamp.
    /// </summary>
    /// <param name="headers">Dictionary of headers.</param>
    /// <param name="body">The raw request body.</param>
    /// <param name="webhookSecret">The webhook signing secret.</param>
    /// <returns>Validation result.</returns>
    public ShipBobWebhookValidationResult Validate(
        IDictionary<string, string> headers,
        string body,
        string webhookSecret)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(body);

        var signatureHeader = GetHeaderValue(headers, SignatureHeader);
        var timestampHeader = GetHeaderValue(headers, TimestampHeader);
        var messageId = GetHeaderValue(headers, MessageIdHeader);

        return ValidateCore(signatureHeader, timestampHeader, messageId, body, webhookSecret);
    }

    private static ShipBobWebhookValidationResult ValidateCore(
        string? signatureHeader,
        string? timestampHeader,
        string? messageId,
        string body,
        string webhookSecret)
    {
        if (string.IsNullOrWhiteSpace(webhookSecret))
        {
            return ShipBobWebhookValidationResult.Failure("Webhook secret not configured");
        }

        if (string.IsNullOrWhiteSpace(signatureHeader))
        {
            return ShipBobWebhookValidationResult.Failure($"Missing {SignatureHeader} header");
        }

        if (string.IsNullOrWhiteSpace(timestampHeader))
        {
            return ShipBobWebhookValidationResult.Failure($"Missing {TimestampHeader} header");
        }

        if (string.IsNullOrWhiteSpace(messageId))
        {
            return ShipBobWebhookValidationResult.Failure($"Missing {MessageIdHeader} header");
        }

        if (!long.TryParse(timestampHeader.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var timestamp))
        {
            return ShipBobWebhookValidationResult.Failure("Invalid timestamp format");
        }

        // Validate timestamp within +/- MaxTimestampAgeSeconds window (tolerates minor clock skew while preventing replays)
        var currentTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var age = currentTimestamp - timestamp;

        if (Math.Abs(age) > MaxTimestampAgeSeconds)
        {
            if (age < 0)
            {
                return ShipBobWebhookValidationResult.Failure($"Timestamp is in the future (skew: {-age}s, max: {MaxTimestampAgeSeconds}s)");
            }

            return ShipBobWebhookValidationResult.Failure($"Timestamp expired (age: {age}s, max: {MaxTimestampAgeSeconds}s)");
        }

        var expectedSignatures = ShipBobWebhookSignature.GetKeys(webhookSecret)
            .Select(key => ShipBobWebhookSignature.Compute(messageId, timestampHeader.Trim(), body, key))
            .ToList();

        // The header lists one or more signatures separated by spaces. Each may carry a version prefix ("v1,").
        var hasSignature = false;
        foreach (var token in signatureHeader.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = token.IndexOf(',');
            if (separator >= 0 && token[..separator] != "v1")
            {
                continue;
            }

            var signature = ShipBobWebhookSignature.DecodeBase64(token[(separator + 1)..]);
            if (signature is not { Length: > 0 })
            {
                continue;
            }

            hasSignature = true;
            if (expectedSignatures.Any(expected => CryptographicOperations.FixedTimeEquals(signature, expected)))
            {
                return ShipBobWebhookValidationResult.Success(messageId);
            }
        }

        return ShipBobWebhookValidationResult.Failure(hasSignature
            ? "Invalid signature. Check that the webhook secret is the one ShipBob shows for this webhook."
            : "Invalid signature format (expected v1,{signature})");
    }

    private static string? GetHeaderValue(HttpRequest request, string headerName)
    {
        if (request.Headers.TryGetValue(headerName, out var values))
        {
            return values.FirstOrDefault();
        }

        return null;
    }

    private static string? GetHeaderValue(IDictionary<string, string> headers, string headerName)
    {
        if (headers.TryGetValue(headerName, out var value))
        {
            return value;
        }

        foreach (var kvp in headers)
        {
            if (string.Equals(kvp.Key, headerName, StringComparison.OrdinalIgnoreCase))
            {
                return kvp.Value;
            }
        }

        return null;
    }
}
