using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Auditing.Models;

namespace Merchello.Core.ConfigSync.Services;

/// <summary>
/// Compares two states of a config file section and names the fields that differ, for the preview and the audit trail.
/// IDs are skipped: an import never changes the ID of something that exists.
/// </summary>
internal static class ConfigSyncFieldDiff
{
    private const int MaxValueLength = 200;

    // Keep the parts of a list item apart. Without them, a rate for region FR without a country reads like a rate for France.
    private const char PartSeparator = '\u001F';
    private const string NoValue = "\0";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Returns every field with its value or, for a list, its items. Nested fields are called <c>checkout.primaryColor</c>.</summary>
    public static Dictionary<string, List<string?>> Read(object section)
    {
        var fields = new Dictionary<string, List<string?>>(StringComparer.Ordinal);
        Add(JsonSerializer.SerializeToElement(section, section.GetType(), Options), string.Empty, fields);
        return fields;
    }

    public static List<FieldChange> Compare(Dictionary<string, List<string?>> before, Dictionary<string, List<string?>> after)
    {
        var changes = new List<FieldChange>();
        foreach (var name in after.Keys.Union(before.Keys, StringComparer.Ordinal))
        {
            var oldItems = before.GetValueOrDefault(name) ?? [];
            var newItems = after.GetValueOrDefault(name) ?? [];
            if (oldItems.SequenceEqual(newItems, StringComparer.Ordinal))
            {
                continue;
            }

            // Of a long list only the items that differ are worth reading. None differ when only the order changed.
            var removed = oldItems.Except(newItems, StringComparer.Ordinal).ToList();
            var added = newItems.Except(oldItems, StringComparer.Ordinal).ToList();
            changes.Add(removed.Count == 0 && added.Count == 0
                ? new FieldChange(name, ToText(oldItems), ToText(newItems))
                : new FieldChange(name, ToText(removed), ToText(added)));
        }

        return changes;
    }

    public static string Describe(IEnumerable<FieldChange> changes)
    {
        var text = string.Join("; ", changes.Select(c => $"{c.FieldName}: {c.OldValue ?? "(none)"} → {c.NewValue ?? "(none)"}"));
        return text.Length <= 1000 ? text : $"{text[..1000]}…";
    }

    public static string ToText(decimal number) => number.ToString("0.############################", CultureInfo.InvariantCulture);

    private static void Add(JsonElement element, string path, Dictionary<string, List<string?>> fields)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject().Where(p => p.Name != "id"))
            {
                Add(property.Value, path.Length == 0 ? property.Name : $"{path}.{property.Name}", fields);
            }
        }
        else
        {
            fields[path] = element.ValueKind == JsonValueKind.Array
                ? element.EnumerateArray().Select(ToItem).ToList()
                : [ToItem(element)];
        }
    }

    private static string? ToItem(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => element.GetString(),
        // SQLite and SQL Server return the same decimal with another scale: 20.0 and 20.00.
        JsonValueKind.Number when element.TryGetDecimal(out var number) =>
            ToText(number),
        JsonValueKind.Object => string.Join(PartSeparator, element.EnumerateObject()
            .Where(p => p.Name != "id")
            .Select(p => ToItem(p.Value) ?? NoValue)),
        _ => element.GetRawText()
    };

    private static string? ToText(List<string?> items)
    {
        if (items.Count == 0 || items.All(x => x == null))
        {
            return null;
        }

        var text = string.Join(", ", items.Select(x => x == null ? null : string.Join(' ', x.Split(PartSeparator).Where(part => part != NoValue))));
        return text.Length <= MaxValueLength
            ? text
            : $"(text of {text.Length.ToString(CultureInfo.InvariantCulture)} characters)";
    }
}
