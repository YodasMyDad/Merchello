using System.Text.Json;
using Merchello.Core.Settings.Services.Interfaces;

namespace Merchello.Core.Shared.Providers;

/// <summary>
/// Shared helper for masking sensitive provider configuration values on API reads
/// and preserving existing secrets on API updates when blank or masked placeholders are submitted.
/// </summary>
public static class ProviderSettingsMaskingHelper
{
    public const string SensitiveMask = "********";

    private static readonly string[] ConnectionTargetKeys = ["shopDomain", "apiBaseUrl", "baseUrl", "endpoint", "host"];

    private static readonly string[] ConnectionTargetKeySuffixes =
        ["url", "uri", "host", "hostname", "domain", "endpoint", "server", "baseaddress"];

    public static HashSet<string> GetSensitiveKeys(IEnumerable<ProviderConfigurationField> fields)
    {
        return fields
            .Where(f => f.IsSensitive && !string.IsNullOrWhiteSpace(f.Key))
            .Select(f => f.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static Dictionary<string, string> FilterToDeclaredKeys(
        IReadOnlyDictionary<string, string>? submitted,
        IEnumerable<ProviderConfigurationField> fields)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (submitted == null || submitted.Count == 0)
        {
            return result;
        }

        var allowedKeys = fields
            .Where(f => !string.IsNullOrWhiteSpace(f.Key))
            .Select(f => f.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (allowedKeys.Count == 0)
        {
            foreach (var kvp in submitted)
            {
                result[kvp.Key] = kvp.Value;
            }

            return result;
        }

        foreach (var kvp in submitted)
        {
            if (allowedKeys.Contains(kvp.Key))
            {
                result[kvp.Key] = kvp.Value;
            }
        }

        return result;
    }

    public static bool HasMaskedSensitiveValues(
        IReadOnlyDictionary<string, string>? submitted,
        IReadOnlySet<string> sensitiveKeys)
    {
        if (submitted == null || sensitiveKeys.Count == 0)
        {
            return false;
        }

        foreach (var key in sensitiveKeys)
        {
            if (submitted.TryGetValue(key, out var val) && IsMaskedValue(val))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true when a credential stored in <paramref name="existing"/> is not re-entered by the submission
    /// (blank, masked or absent). The backoffice submits unchanged secrets as blank, so where stored credentials may
    /// not follow the configuration (e.g. a connection-target change) callers must ask for re-entry instead of
    /// silently dropping the stored credential.
    /// </summary>
    public static bool HasStoredSensitiveValuesNotReentered(
        IReadOnlyDictionary<string, string>? submitted,
        IReadOnlyDictionary<string, string>? existing,
        IReadOnlySet<string> sensitiveKeys)
    {
        if (existing == null || sensitiveKeys.Count == 0)
        {
            return false;
        }

        foreach (var key in sensitiveKeys)
        {
            if (!existing.TryGetValue(key, out var storedValue) || string.IsNullOrWhiteSpace(storedValue))
            {
                continue;
            }

            string? submittedValue = null;
            var isSubmitted = submitted != null && submitted.TryGetValue(key, out submittedValue);
            if (!isSubmitted || string.IsNullOrWhiteSpace(submittedValue) || IsMaskedValue(submittedValue))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsCrossingGlobalToStoreOverride(Guid? existingStoreId, IStoreContext? storeContext)
    {
        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        return targetStoreId.HasValue && !existingStoreId.HasValue;
    }

    public static bool HasConnectionTargetChanged(
        IReadOnlyDictionary<string, string>? submitted,
        IReadOnlyDictionary<string, string>? existing,
        IEnumerable<ProviderConfigurationField> fields)
    {
        var urlFieldKeys = fields
            .Where(f => f.FieldType == ConfigurationFieldType.Url && !string.IsNullOrWhiteSpace(f.Key))
            .Select(f => f.Key);

        return HasConnectionTargetChanged(submitted, existing, urlFieldKeys);
    }

    /// <summary>
    /// Returns true when a submitted value for a connection-target key (a declared URL field, or a key named like a
    /// URL/host/domain/endpoint) differs from the stored value. Blank-to-value and value-to-blank count as changes, and
    /// the full URL (scheme, host, port, path, query) is compared; host case and a trailing slash are ignored.
    /// Keys absent from <paramref name="submitted"/> are treated as unchanged.
    /// </summary>
    public static bool HasConnectionTargetChanged(
        IReadOnlyDictionary<string, string>? submitted,
        IReadOnlyDictionary<string, string>? existing,
        IEnumerable<string> additionalTargetKeys)
    {
        if (submitted == null || existing == null || existing.Count == 0)
        {
            return false;
        }

        var declaredTargetKeys = additionalTargetKeys
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var existingLookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in existing)
        {
            existingLookup[kvp.Key] = kvp.Value;
        }

        foreach (var kvp in submitted)
        {
            if (!declaredTargetKeys.Contains(kvp.Key) && !IsConnectionTargetKeyName(kvp.Key))
            {
                continue;
            }

            var existingNorm = NormalizeTargetValue(existingLookup.GetValueOrDefault(kvp.Key));
            var submittedNorm = NormalizeTargetValue(kvp.Value);
            if (!string.Equals(existingNorm, submittedNorm, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsConnectionTargetKeyName(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        return ConnectionTargetKeys.Contains(key, StringComparer.OrdinalIgnoreCase) ||
               ConnectionTargetKeySuffixes.Any(suffix => key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeTargetValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
        {
            // Uri canonicalises scheme and host to lower case and drops the scheme's default port;
            // path and query stay case-sensitive.
            return uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + uri.Query;
        }

        // Bare host[:port][/path] value (e.g. "store.myshopify.com"): only the host part is case-insensitive.
        var withoutTrailingSlash = trimmed.TrimEnd('/');
        var pathStart = withoutTrailingSlash.IndexOf('/');
        return pathStart < 0
            ? withoutTrailingSlash.ToLowerInvariant()
            : withoutTrailingSlash[..pathStart].ToLowerInvariant() + withoutTrailingSlash[pathStart..];
    }

    public static Dictionary<string, string> ParseSettingsAsStrings(string? settingsJson)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(settingsJson))
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(settingsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                result[prop.Name] = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString() ?? string.Empty,
                    JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => prop.Value.GetRawText()
                };
            }
        }
        catch (JsonException)
        {
            // Invalid JSON returns empty dictionary rather than crashing backoffice read
        }

        return result;
    }

    public static Dictionary<string, string> MaskSensitiveValues(
        IReadOnlyDictionary<string, string> values,
        IReadOnlySet<string> sensitiveKeys)
    {
        var masked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in values)
        {
            if (sensitiveKeys.Contains(kvp.Key) && !string.IsNullOrEmpty(kvp.Value))
            {
                masked[kvp.Key] = SensitiveMask;
            }
            else
            {
                masked[kvp.Key] = kvp.Value;
            }
        }

        return masked;
    }

    public static Dictionary<string, string> MergeWithExistingSecrets(
        IReadOnlyDictionary<string, string>? submitted,
        IReadOnlyDictionary<string, string>? existing,
        IReadOnlySet<string> sensitiveKeys)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (submitted != null)
        {
            foreach (var kvp in submitted)
            {
                merged[kvp.Key] = kvp.Value;
            }
        }

        foreach (var key in sensitiveKeys)
        {
            var submittedValue = merged.GetValueOrDefault(key);
            var shouldKeepExisting = string.IsNullOrWhiteSpace(submittedValue) || IsMaskedValue(submittedValue);
            if (!shouldKeepExisting)
            {
                continue;
            }

            if (existing != null && existing.TryGetValue(key, out var existingValue) && !string.IsNullOrEmpty(existingValue))
            {
                merged[key] = existingValue;
            }
            else
            {
                merged.Remove(key);
            }
        }

        return merged;
    }

    public static bool IsMaskedValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (value == SensitiveMask)
        {
            return true;
        }

        var bulletMask = new string('\u2022', 8);
        var mojibakeBulletMask = string.Concat(Enumerable.Repeat("\u00E2\u20AC\u00A2", 8));
        return value == bulletMask || value == mojibakeBulletMask;
    }
}
