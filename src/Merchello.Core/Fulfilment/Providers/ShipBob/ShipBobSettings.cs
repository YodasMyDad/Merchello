using System.Globalization;
using System.Text.Json;

namespace Merchello.Core.Fulfilment.Providers.ShipBob;

/// <summary>
/// Configuration settings for ShipBob fulfilment provider.
/// Serialized to/from FulfilmentProviderConfiguration.SettingsJson.
/// </summary>
public sealed record ShipBobSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public const string ProductionApiBaseUrl = "https://api.shipbob.com";
    public const string SandboxApiBaseUrl = "https://sandbox-api.shipbob.com";

    /// <summary>
    /// ShipBob API base URL. Defaults to production.
    /// </summary>
    public string ApiBaseUrl { get; init; } = ProductionApiBaseUrl;

    /// <summary>
    /// Validates that a ShipBob API base URL targets an official ShipBob HTTPS endpoint.
    /// </summary>
    public static bool IsAllowedApiBaseUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(uri.AbsolutePath) && uri.AbsolutePath != "/")
        {
            return false;
        }

        return string.Equals(uri.Host, "api.shipbob.com", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(uri.Host, "sandbox-api.shipbob.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// API version to use (e.g., "2026-01").
    /// </summary>
    public string ApiVersion { get; init; } = "2026-01";

    /// <summary>
    /// Personal Access Token for authentication.
    /// </summary>
    public string? PersonalAccessToken { get; init; }

    /// <summary>
    /// ShipBob Channel ID (required header for all API calls).
    /// </summary>
    public int? ChannelId { get; init; }

    /// <summary>
    /// Webhook secret for signature validation.
    /// </summary>
    public string? WebhookSecret { get; init; }

    /// <summary>
    /// Default fulfillment center ID (optional, for order routing).
    /// </summary>
    public int? DefaultFulfillmentCenterId { get; init; }

    /// <summary>
    /// Request timeout in seconds.
    /// </summary>
    public int TimeoutSeconds { get; init; } = 30;

    /// <summary>
    /// Whether to enable debug logging of API requests/responses.
    /// </summary>
    public bool EnableDebugLogging { get; init; }

    /// <summary>
    /// Default shipping method when no category mapping matches or category is null.
    /// </summary>
    public string? DefaultShippingMethod { get; init; }

    /// <summary>
    /// Validates the settings are complete for API operations.
    /// </summary>
    public bool IsValid =>
        !string.IsNullOrWhiteSpace(PersonalAccessToken) &&
        ChannelId.HasValue &&
        IsAllowedApiBaseUrl(ApiBaseUrl);

    /// <summary>
    /// Gets the full base URL including API version.
    /// </summary>
    public string GetVersionedBaseUrl() =>
        $"{ApiBaseUrl.TrimEnd('/')}/{ApiVersion}";

    /// <summary>
    /// Parses settings from JSON string, supporting both native JSON primitives and backoffice stringified values.
    /// </summary>
    public static ShipBobSettings? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var apiBaseUrl = ReadOptionalString(root, nameof(ApiBaseUrl)) ?? ProductionApiBaseUrl;
            if (!IsAllowedApiBaseUrl(apiBaseUrl))
            {
                return null;
            }

            var apiVersion = ReadOptionalString(root, nameof(ApiVersion)) ?? "2026-01";
            var timeoutSeconds = ReadInt(root, nameof(TimeoutSeconds), 30);

            return new ShipBobSettings
            {
                ApiBaseUrl = apiBaseUrl,
                ApiVersion = apiVersion,
                PersonalAccessToken = ReadOptionalString(root, nameof(PersonalAccessToken)),
                ChannelId = ReadNullableInt(root, nameof(ChannelId)),
                WebhookSecret = ReadOptionalString(root, nameof(WebhookSecret)),
                DefaultFulfillmentCenterId = ReadNullableInt(root, nameof(DefaultFulfillmentCenterId)),
                TimeoutSeconds = timeoutSeconds > 0 ? timeoutSeconds : 30,
                EnableDebugLogging = ReadBool(root, nameof(EnableDebugLogging), false),
                DefaultShippingMethod = ReadOptionalString(root, nameof(DefaultShippingMethod))
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement root, string propertyName, out JsonElement value)
    {
        if (root.TryGetProperty(propertyName, out value))
        {
            return true;
        }

        foreach (var prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? ReadOptionalString(JsonElement root, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(root, propertyName, out var element) ||
            element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        var value = element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : element.ToString();

        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static int? ReadNullableInt(JsonElement root, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(root, propertyName, out var element) ||
            element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var numberValue))
        {
            return numberValue;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            var str = element.GetString();
            if (string.IsNullOrWhiteSpace(str))
            {
                return null;
            }

            if (int.TryParse(str.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static int ReadInt(JsonElement root, string propertyName, int defaultValue) =>
        ReadNullableInt(root, propertyName) ?? defaultValue;

    private static bool ReadBool(JsonElement root, string propertyName, bool defaultValue)
    {
        if (!TryGetPropertyIgnoreCase(root, propertyName, out var element) ||
            element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return defaultValue;
        }

        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when element.TryGetInt32(out var n) => n != 0,
            JsonValueKind.String => ParseBoolString(element.GetString(), defaultValue),
            _ => defaultValue
        };
    }

    private static bool ParseBoolString(string? raw, bool defaultValue)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        var trimmed = raw.Trim();
        if (bool.TryParse(trimmed, out var parsed))
        {
            return parsed;
        }

        return trimmed switch
        {
            "1" => true,
            "0" => false,
            _ => defaultValue
        };
    }

    /// <summary>
    /// Serializes settings to JSON string.
    /// </summary>
    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
}
