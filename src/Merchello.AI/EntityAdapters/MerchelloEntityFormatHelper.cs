using System.Globalization;
using System.Text;
using System.Text.Json;
using Merchello.AI.Security;
using Merchello.Core.Mcp.Security;
using Umbraco.AI.Core.EntityAdapter;

namespace Merchello.AI.EntityAdapters;

/// <summary>
/// Formats serialized Merchello entity payloads into clean, structured Markdown for LLM prompts and Copilot context.
/// </summary>
internal static class MerchelloEntityFormatHelper
{
    internal static string FormatEntity(
        AISerializedEntity entity,
        string displayType,
        params string[] excludedRootKeys) =>
        MerchelloAIOutputSanitizer.WrapMarkdown(FormatEntityCore(entity, displayType, excludedRootKeys));

    internal static string FormatEntityCore(
        AISerializedEntity entity,
        string displayType,
        params string[] excludedRootKeys)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## {displayType}: {entity.Name}");
        sb.AppendLine($"- **Entity Type**: `{entity.EntityType}`");
        sb.AppendLine($"- **ID**: `{entity.Unique}`");

        if (entity.Data.ValueKind != JsonValueKind.Object)
        {
            return sb.ToString().TrimEnd();
        }

        var excluded = new HashSet<string>(excludedRootKeys, StringComparer.OrdinalIgnoreCase)
        {
            "properties"
        };

        AppendScalarSummary(sb, entity.Data, excluded);
        AppendPropertiesSection(sb, entity.Data);

        return sb.ToString().TrimEnd();
    }

    internal static void AppendScalarSummary(
        StringBuilder sb,
        JsonElement data,
        IReadOnlySet<string> excludedKeys)
    {
        foreach (var prop in data.EnumerateObject())
        {
            if (excludedKeys.Contains(prop.Name))
            {
                continue;
            }

            if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.Null or JsonValueKind.Undefined)
            {
                continue;
            }

            var formatted = McpOutputFilter.IsSensitiveKeyName(prop.Name)
                ? McpOutputFilter.RedactedPlaceholder
                : FormatScalar(prop.Value);
            if (!string.IsNullOrWhiteSpace(formatted))
            {
                sb.AppendLine($"- **{HumanizeKey(prop.Name)}**: {formatted}");
            }
        }
    }

    internal static void AppendPropertiesSection(StringBuilder sb, JsonElement data)
    {
        if (!data.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var hasAny = false;
        foreach (var item in properties.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!hasAny)
            {
                sb.AppendLine();
                sb.AppendLine("### Fields");
                hasAny = true;
            }

            var alias = TryGetString(item, "alias") ?? "unknown";
            var label = TryGetString(item, "label") ?? HumanizeKey(alias);
            var valueText = McpOutputFilter.IsSensitiveKeyName(alias) || McpOutputFilter.IsSensitiveKeyName(label)
                ? McpOutputFilter.RedactedPlaceholder
                : item.TryGetProperty("value", out var valueProp)
                    ? FormatValue(valueProp)
                    : "(empty)";

            if (valueText.Contains('\n'))
            {
                sb.AppendLine($"- **{label}** (`{alias}`):");
                foreach (var line in valueText.Split('\n'))
                {
                    sb.AppendLine($"  {line.TrimEnd('\r')}");
                }
            }
            else
            {
                sb.AppendLine($"- **{label}** (`{alias}`): {valueText}");
            }
        }
    }

    internal static string? TryGetString(JsonElement obj, string propertyName)
    {
        if (obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty(propertyName, out var el)
            && el.ValueKind == JsonValueKind.String)
        {
            return el.GetString();
        }

        return null;
    }

    internal static string FormatValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => "(empty)",
        JsonValueKind.String => string.IsNullOrWhiteSpace(element.GetString()) ? "(empty)" : element.GetString()!,
        JsonValueKind.True => "Yes",
        JsonValueKind.False => "No",
        JsonValueKind.Number => element.GetRawText(),
        JsonValueKind.Array => FormatInlineArray(element),
        JsonValueKind.Object => element.GetRawText(),
        _ => element.GetRawText()
    };

    private static string FormatScalar(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString() ?? string.Empty,
        JsonValueKind.True => "Yes",
        JsonValueKind.False => "No",
        JsonValueKind.Number => element.GetRawText(),
        _ => string.Empty
    };

    private static string FormatInlineArray(JsonElement array)
    {
        var values = new List<string>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
            {
                values.Add(FormatScalar(item));
            }
            else
            {
                values.Add(item.GetRawText());
            }
        }

        return values.Count == 0 ? "(none)" : string.Join(", ", values);
    }

    internal static string HumanizeKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return key;
        }

        var sb = new StringBuilder(key.Length + 8);
        for (var i = 0; i < key.Length; i++)
        {
            var c = key[i];
            if (i == 0)
            {
                sb.Append(char.ToUpper(c, CultureInfo.InvariantCulture));
            }
            else if (char.IsUpper(c) && !char.IsUpper(key[i - 1]))
            {
                sb.Append(' ');
                sb.Append(c);
            }
            else if (c is '_' or '-')
            {
                sb.Append(' ');
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }
}
