using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Merchello.Core.Mcp.Security;

/// <summary>
/// Wraps store/catalog/customer/order/CSV text returned through MCP in <c>&lt;untrusted&gt;...&lt;/untrusted&gt;</c>
/// markers to defend connected LLMs against indirect prompt injection.
/// Neutralizes nested breakout tags and dangerous Unicode bidirectional/control characters.
/// </summary>
public static partial class McpUntrustedWrapper
{
    public const string OpenTag = "<untrusted>";
    public const string CloseTag = "</untrusted>";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Sanitizes and wraps a single untrusted string in <c>&lt;untrusted&gt;...&lt;/untrusted&gt;</c>.
    /// </summary>
    public static string WrapText(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var cleaned = StripControlAndBidiChars(value);
        cleaned = NeutralizeUntrustedTags(cleaned);
        return $"{OpenTag}{cleaned}{CloseTag}";
    }

    /// <summary>
    /// Recursively walks a <see cref="JsonNode"/> and wraps string values whose property name matches
    /// <paramref name="untrustedKeys"/> (case-insensitive).
    /// </summary>
    public static void WrapJsonKeys(JsonNode? node, IReadOnlySet<string> untrustedKeys)
    {
        if (node == null || untrustedKeys.Count == 0)
        {
            return;
        }

        var normalizedKeys = untrustedKeys is HashSet<string> hs &&
                             ReferenceEquals(hs.Comparer, StringComparer.OrdinalIgnoreCase)
            ? hs
            : new HashSet<string>(untrustedKeys, StringComparer.OrdinalIgnoreCase);

        WrapJsonKeysCore(node, normalizedKeys);
    }

    private static void WrapJsonKeysCore(JsonNode? node, HashSet<string> untrustedKeys)
    {
        if (node == null)
        {
            return;
        }

        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(kvp => kvp.Key).ToList())
                {
                    var child = obj[key];
                    if (child == null)
                    {
                        continue;
                    }

                    if (untrustedKeys.Contains(key))
                    {
                        if (child is JsonValue val && val.TryGetValue<string>(out var strVal))
                        {
                            obj[key] = JsonValue.Create(WrapText(strVal));
                        }
                        else if (child is JsonArray arr)
                        {
                            WrapArrayStrings(arr);
                        }
                        else
                        {
                            WrapJsonKeysCore(child, untrustedKeys);
                        }
                    }
                    else
                    {
                        WrapJsonKeysCore(child, untrustedKeys);
                    }
                }
                break;

            case JsonArray array:
                foreach (var item in array)
                {
                    WrapJsonKeysCore(item, untrustedKeys);
                }
                break;
        }
    }

    /// <summary>
    /// Parses a JSON payload, wraps matching keys, and returns the re-serialized JSON string.
    /// Falls back cleanly to wrapping raw text if input is not JSON.
    /// </summary>
    public static string WrapJsonString(string json, IReadOnlySet<string> untrustedKeys)
    {
        if (string.IsNullOrWhiteSpace(json) || untrustedKeys.Count == 0)
        {
            return json;
        }

        try
        {
            var node = JsonNode.Parse(json);
            if (node == null)
            {
                return json;
            }

            WrapJsonKeys(node, untrustedKeys);
            return node.ToJsonString(SerializerOptions);
        }
        catch (JsonException)
        {
            return WrapText(json);
        }
    }

    private static void WrapArrayStrings(JsonArray array)
    {
        for (var i = 0; i < array.Count; i++)
        {
            if (array[i] is JsonValue val && val.TryGetValue<string>(out var strVal))
            {
                array[i] = JsonValue.Create(WrapText(strVal));
            }
        }
    }

    private static string StripControlAndBidiChars(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (IsDisallowedChar(ch))
            {
                continue;
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static bool IsDisallowedChar(char ch)
    {
        // Strip ASCII control characters except tab, LF, CR
        if (ch < 0x20 && ch is not ('\t' or '\n' or '\r'))
        {
            return true;
        }

        if (ch == 0x7F)
        {
            return true;
        }

        // Strip Unicode bidirectional control/override/isolate characters (Trojan Source / injection obfuscation)
        return ch is '\u061C'
            or '\u200E'
            or '\u200F'
            or (>= '\u202A' and <= '\u202E')
            or (>= '\u2066' and <= '\u2069');
    }

    private static string NeutralizeUntrustedTags(string value) =>
        UntrustedTagRegex().Replace(value, static match =>
            match.Value.Replace("<", "&lt;", StringComparison.Ordinal)
                       .Replace(">", "&gt;", StringComparison.Ordinal));

    [GeneratedRegex(@"<\s*/?\s*untrusted\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UntrustedTagRegex();
}
