using System.Text.Json;

namespace Merchello.Core.Mcp.Tools;

public static class McpToolJsonHelper
{
    public static string? GetOptionalString(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String => string.IsNullOrWhiteSpace(prop.GetString()) ? null : prop.GetString()!.Trim(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => prop.ToString()
        };
    }

    public static int GetInt(JsonElement args, string name, int defaultValue, int min, int max)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var prop))
        {
            return defaultValue;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var val))
        {
            return Math.Clamp(val, min, max);
        }

        if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), out var parsed))
        {
            return Math.Clamp(parsed, min, max);
        }

        return defaultValue;
    }

    public static decimal? GetOptionalDecimal(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var val))
        {
            return val;
        }

        if (prop.ValueKind == JsonValueKind.String && decimal.TryParse(prop.GetString(), out var parsed))
        {
            return parsed;
        }

        return null;
    }

    public static bool? GetOptionalBool(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(prop.GetString(), out var b) => b,
            _ => null
        };
    }

    public static Guid? GetOptionalGuid(JsonElement args, string name)
    {
        var str = GetOptionalString(args, name);
        return Guid.TryParse(str, out var guid) ? guid : null;
    }

    public static DateTime? GetOptionalDateTimeUtc(JsonElement args, string name)
    {
        var str = GetOptionalString(args, name);
        if (string.IsNullOrWhiteSpace(str))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(str, out var dto))
        {
            return dto.UtcDateTime;
        }

        if (DateTime.TryParse(str, out var dt))
        {
            return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
        }

        return null;
    }

    public static List<string> GetStringList(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object ||
            !args.TryGetProperty(name, out var prop) ||
            prop.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<string>();
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var s = item.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    list.Add(s);
                }
            }
        }

        return list;
    }

    public static Dictionary<string, string> GetStringDictionary(JsonElement args, string name)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (args.ValueKind != JsonValueKind.Object ||
            !args.TryGetProperty(name, out var prop) ||
            prop.ValueKind != JsonValueKind.Object)
        {
            return dict;
        }

        foreach (var kvp in prop.EnumerateObject())
        {
            dict[kvp.Name] = kvp.Value.ValueKind switch
            {
                JsonValueKind.String => kvp.Value.GetString() ?? string.Empty,
                JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => kvp.Value.GetRawText()
            };
        }

        return dict;
    }
}
