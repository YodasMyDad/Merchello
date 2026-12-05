using System.Text.Json;

namespace Merchello.Core.Shared.Providers;

/// <summary>
/// Shared helper for masking sensitive provider configuration values on API reads
/// and preserving existing secrets on API updates when blank or masked placeholders are submitted.
/// </summary>
public static class ProviderSettingsMaskingHelper
{
    public const string SensitiveMask = "********";

    public static HashSet<string> GetSensitiveKeys(IEnumerable<ProviderConfigurationField> fields)
    {
        return fields
            .Where(f => f.IsSensitive && !string.IsNullOrWhiteSpace(f.Key))
            .Select(f => f.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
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
