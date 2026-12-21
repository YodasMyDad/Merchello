using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Mcp.Security;

namespace Merchello.AI.Security;

/// <summary>
/// Centralizes untrusted prompt-injection boundary wrapping (<c>&lt;untrusted&gt;...&lt;/untrusted&gt;</c>)
/// and secret redaction (<see cref="McpOutputFilter"/>) for <c>Merchello.AI</c> tools and entity adapters.
/// </summary>
internal static class MerchelloAIOutputSanitizer
{
    internal static string? WrapText(string? value)
    {
        if (value is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        return McpUntrustedWrapper.WrapText(McpOutputFilter.RedactSecrets(value));
    }

    internal static string? MaskEmail(string? email) =>
        string.IsNullOrWhiteSpace(email) ? null : AbandonedCheckoutService.MaskEmail(email);

    internal static string? FormatCustomerEmail(string? email, bool canReadCustomerPii)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        return canReadCustomerPii
            ? WrapText(email)
            : WrapText(MaskEmail(email));
    }

    internal static string? RedactText(string? value)
    {
        if (value is null)
        {
            return null;
        }

        return McpOutputFilter.RedactSecrets(value);
    }

    internal static List<string> WrapList(IEnumerable<string>? values)
    {
        if (values is null)
        {
            return [];
        }

        return values
            .Select(v => WrapText(v) ?? string.Empty)
            .ToList();
    }

    internal static string WrapMarkdown(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return string.Empty;
        }

        var redacted = McpOutputFilter.RedactSecrets(markdown);
        return McpUntrustedWrapper.WrapText(redacted);
    }

    internal static JsonNode? WrapUntrustedObject(
        object? payload,
        IReadOnlySet<string> untrustedKeys,
        IReadOnlyCollection<string>? wrapDictionaryPropertiesNamed = null)
    {
        if (payload is null)
        {
            return null;
        }

        var node = JsonSerializer.SerializeToNode(payload, CamelCaseOptions);
        if (node is null)
        {
            return null;
        }

        var dictProps = wrapDictionaryPropertiesNamed is { Count: > 0 }
            ? new HashSet<string>(wrapDictionaryPropertiesNamed, StringComparer.OrdinalIgnoreCase)
            : null;

        SanitizeJsonNode(node, untrustedKeys, dictProps, insideUntrustedDictionary: false);
        return node;
    }

    private static readonly JsonSerializerOptions CamelCaseOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static void SanitizeJsonNode(
        JsonNode node,
        IReadOnlySet<string> untrustedKeys,
        HashSet<string>? dictProps,
        bool insideUntrustedDictionary)
    {
        if (node is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++)
            {
                var item = array[i];
                if (item is null)
                {
                    continue;
                }

                if (insideUntrustedDictionary && item is JsonValue val && val.TryGetValue<string>(out var itemStr))
                {
                    if (!IsAlreadyRedactedPlaceholder(itemStr))
                    {
                        array[i] = WrapText(itemStr);
                    }
                }
                else
                {
                    SanitizeJsonNode(item, untrustedKeys, dictProps, insideUntrustedDictionary);
                }
            }

            return;
        }

        if (node is not JsonObject obj)
        {
            return;
        }

        var keys = obj.Select(kvp => kvp.Key).ToList();
        foreach (var key in keys)
        {
            var value = obj[key];
            if (value is null)
            {
                continue;
            }

            if (McpOutputFilter.IsSensitiveKeyName(key))
            {
                obj[key] = McpOutputFilter.RedactedPlaceholder;
                continue;
            }

            var isDictProp = dictProps != null && dictProps.Contains(key);
            if (value is JsonValue jsonVal && jsonVal.TryGetValue<string>(out var strVal))
            {
                if ((insideUntrustedDictionary || untrustedKeys.Contains(key)) &&
                    !IsAlreadyRedactedPlaceholder(strVal))
                {
                    obj[key] = WrapText(strVal);
                }
            }
            else
            {
                SanitizeJsonNode(value, untrustedKeys, dictProps, insideUntrustedDictionary || isDictProp);
            }
        }
    }

    private static bool IsAlreadyRedactedPlaceholder(string? value) =>
        string.IsNullOrWhiteSpace(value) ||
        string.Equals(value, McpOutputFilter.RedactedPlaceholder, StringComparison.Ordinal) ||
        value.All(c => c == '*');

    internal static Dictionary<string, object?>? SanitizeObjectDictionary(IDictionary<string, object?>? source)
    {
        if (source is null)
        {
            return null;
        }

        var result = new Dictionary<string, object?>(source.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in source)
        {
            if (McpOutputFilter.IsSensitiveKeyName(key))
            {
                result[key] = McpOutputFilter.RedactedPlaceholder;
                continue;
            }

            result[key] = SanitizeValue(value);
        }

        return result;
    }

    private static object? SanitizeValue(object? value)
    {
        return value switch
        {
            null => null,
            string str => WrapText(str),
            JsonElement element => SanitizeJsonElement(element),
            IDictionary<string, object?> dict => SanitizeObjectDictionary(dict),
            IEnumerable<string> strings => WrapList(strings),
            IEnumerable<object?> items => items.Select(SanitizeValue).ToList(),
            _ => value
        };
    }

    private static object? SanitizeJsonElement(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return null;

            case JsonValueKind.String:
                return WrapText(element.GetString());

            case JsonValueKind.True:
                return true;

            case JsonValueKind.False:
                return false;

            case JsonValueKind.Number:
                return element.TryGetDecimal(out var dec) ? dec : element.GetDouble();

            case JsonValueKind.Array:
                var list = new List<object?>();
                foreach (var item in element.EnumerateArray())
                {
                    list.Add(SanitizeJsonElement(item));
                }
                return list;

            case JsonValueKind.Object:
                var obj = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in element.EnumerateObject())
                {
                    if (McpOutputFilter.IsSensitiveKeyName(prop.Name))
                    {
                        obj[prop.Name] = McpOutputFilter.RedactedPlaceholder;
                        continue;
                    }

                    obj[prop.Name] = SanitizeJsonElement(prop.Value);
                }
                return obj;

            default:
                return WrapText(element.GetRawText());
        }
    }
}
