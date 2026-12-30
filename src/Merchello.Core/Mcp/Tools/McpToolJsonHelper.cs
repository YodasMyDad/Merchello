using System.Globalization;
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

        return ReadWholeNumber(prop) is { } number ? Math.Clamp(number, min, max) : defaultValue;
    }

    /// <summary>
    /// Reads a whole number. Many clients send it as <c>5.0</c>, which JSON does not tell apart from <c>5</c>.
    /// </summary>
    public static int? ReadWholeNumber(JsonElement value)
    {
        var number = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDecimal(out var parsed) => parsed,
            JsonValueKind.String when decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => 0.5m
        };
        return number == decimal.Truncate(number) && number is >= int.MinValue and <= int.MaxValue ? (int)number : null;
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

        if (prop.ValueKind == JsonValueKind.String && decimal.TryParse(prop.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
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

    /// <summary>Reads a date. One without a time zone is in UTC, as the names of the arguments say.</summary>
    public static DateTime? GetOptionalDateTimeUtc(JsonElement args, string name) =>
        DateTimeOffset.TryParse(
            GetOptionalString(args, name),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var date)
            ? date.UtcDateTime
            : null;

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
