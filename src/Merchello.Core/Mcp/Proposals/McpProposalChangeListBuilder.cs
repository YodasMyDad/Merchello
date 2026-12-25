using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// Makes the complete list of changes from a proposal payload. It walks the payload itself, so a value that will
/// be applied cannot be missing from the list, whatever the handler does.
/// </summary>
internal static partial class McpProposalChangeListBuilder
{
    private const string DefaultLabel = "Record";

    public static List<McpProposalChangeItem> Build(
        JsonObject payload,
        McpProposalState state,
        IReadOnlyDictionary<string, string> names)
    {
        var changes = new List<McpProposalChangeItem>();
        var walker = new Walker(state, names, changes);
        walker.WalkObject(
            payload,
            state.Current,
            string.Empty,
            string.Empty,
            state.EntityLabels.GetValueOrDefault(string.Empty, DefaultLabel),
            state.IsNew || state.Current == null);

        changes.AddRange(state.Effects.Select(e => Create(WithNames(e.Entity, names), e.Field, e.OldValue, e.NewValue, e.Operation, e.Note)));
        return changes;
    }

    /// <summary>
    /// The shown changes that are no longer true, compared with a list that was just built.
    /// </summary>
    public static List<McpProposalChangeItem> FindOutdated(
        IReadOnlyList<McpProposalChangeItem> shown,
        IReadOnlyList<McpProposalChangeItem> fresh)
    {
        var remaining = fresh.Select(Key).GroupBy(k => k).ToDictionary(g => g.Key, g => g.Count());
        var outdated = new List<McpProposalChangeItem>();
        foreach (var item in shown)
        {
            var key = Key(item);
            if (remaining.TryGetValue(key, out var count) && count > 0)
            {
                remaining[key] = count - 1;
            }
            else
            {
                outdated.Add(item);
            }
        }

        // A value that equalled the current one when it was staged, and therefore was not shown, but would be a change now.
        if (outdated.Count == 0 && remaining.Any(r => r.Value > 0))
        {
            var keys = remaining.Where(r => r.Value > 0).Select(r => r.Key).ToHashSet();
            outdated.AddRange(fresh.Where(item => keys.Contains(Key(item))));
        }

        return outdated;
    }

    private static (string, string, string?, string?, string) Key(McpProposalChangeItem item) =>
        (item.Entity, item.Field, item.OldValue, item.NewValue, item.Operation);

    private sealed class Walker(
        McpProposalState state,
        IReadOnlyDictionary<string, string> names,
        List<McpProposalChangeItem> changes)
    {
        public void WalkObject(
            JsonObject payload,
            JsonObject? current,
            string path,
            string entityPath,
            string label,
            bool isNew)
        {
            foreach (var (name, value) in payload)
            {
                var childPath = path.Length == 0 ? name : $"{path}.{name}";
                Walk(value, McpProposalJson.GetProperty(current, name), childPath, entityPath, label, isNew);
            }
        }

        private void Walk(JsonNode? value, JsonNode? current, string path, string entityPath, string label, bool isNew)
        {
            if (value is JsonObject child && current is null or JsonObject)
            {
                // An object without fields asks for nothing. The value checker refuses one for a record that does not exist.
                if (child.Count == 0)
                {
                    return;
                }

                if (state.EntityLabels.TryGetValue(path, out var childLabel))
                {
                    WalkObject(child, current as JsonObject, path, path, childLabel, current == null);
                }
                else
                {
                    WalkObject(child, current as JsonObject, path, entityPath, label, isNew);
                }

                return;
            }

            if (value is JsonArray items && HasNamedElements(path))
            {
                var currentItems = current as JsonArray;
                for (var i = 0; i < items.Count; i++)
                {
                    var itemPath = $"{path}[{i}]";
                    var itemLabel = state.EntityLabels.GetValueOrDefault(itemPath, $"{label} {itemPath}");
                    var currentItem = currentItems != null && i < currentItems.Count ? currentItems[i] : null;
                    Walk(items[i], currentItem, itemPath, itemPath, itemLabel, currentItem == null);
                }

                return;
            }

            if (AreEqual(value, current))
            {
                return;
            }

            changes.Add(Create(
                WithNames(label, names),
                FieldName(path, entityPath),
                Format(current, names),
                Format(value, names),
                isNew ? "create" : value == null ? "clear" : "update",
                state.Notes.GetValueOrDefault(path)));
        }

        private bool HasNamedElements(string path) =>
            state.EntityLabels.Keys.Any(key =>
                key.StartsWith(path, StringComparison.Ordinal) && key.Length > path.Length && key[path.Length] == '[');

        private string FieldName(string path, string entityPath)
        {
            var dictionary = state.DictionaryPaths.FirstOrDefault(d => path.StartsWith($"{d}.", StringComparison.Ordinal));
            if (dictionary != null)
            {
                return path[(dictionary.Length + 1)..];
            }

            var relative = path.Length == entityPath.Length ? path : path[entityPath.Length..].TrimStart('.');
            return string.Join('.', relative.Split('.').Select(s => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..]));
        }
    }

    private static McpProposalChangeItem Create(
        string entity,
        string field,
        string? oldValue,
        string? newValue,
        string operation,
        string? note = null) => new()
    {
        Entity = entity,
        Field = field,
        OldValue = oldValue,
        NewValue = newValue,
        Operation = operation,
        Note = note,
        Alerts = McpProposalValueInspector.Inspect(oldValue, newValue)
    };

    private static string WithNames(string label, IReadOnlyDictionary<string, string> names) =>
        GuidRegex().Replace(label, match => names.GetValueOrDefault(match.Value) ?? match.Value);

    [GeneratedRegex("[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}", RegexOptions.CultureInvariant)]
    private static partial Regex GuidRegex();

    internal static bool AreEqual(JsonNode? left, JsonNode? right)
    {
        if (IsEmpty(left) && IsEmpty(right))
        {
            return true;
        }

        switch (left, right)
        {
            case (null, _) or (_, null):
                return false;
            case (JsonObject a, JsonObject b):
                return a.Select(p => p.Key).Union(b.Select(p => p.Key), StringComparer.OrdinalIgnoreCase)
                    .All(key => AreEqual(McpProposalJson.GetProperty(a, key), McpProposalJson.GetProperty(b, key)));
            case (JsonArray a, JsonArray b):
                return a.Count == b.Count && a.Zip(b).All(pair => AreEqual(pair.First, pair.Second));
            case (JsonValue a, JsonValue b):
                return ScalarText(a) == ScalarText(b) && a.GetValueKind() == b.GetValueKind();
            default:
                return false;
        }
    }

    /// <summary>
    /// No value, an empty list and empty text mean the same in every payload.
    /// </summary>
    private static bool IsEmpty(JsonNode? node) =>
        node is null or JsonArray { Count: 0 } ||
        (node is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.ToString().Length == 0);

    /// <summary>
    /// The complete value as text. Lists have one item per line; text inside lists and objects is quoted, so one
    /// item cannot be made to look like two.
    /// </summary>
    private static string? Format(JsonNode? node, IReadOnlyDictionary<string, string> names) => node switch
    {
        _ when IsEmpty(node) => null,
        JsonArray array => string.Join('\n', array.Select(item => FormatNested(item, names))),
        JsonObject => FormatNested(node, names),
        JsonValue value => WithName(WithoutJsonEscapes(ScalarText(value)), names),
        _ => node!.ToJsonString(McpProposalJson.Options)
    };

    /// <summary>
    /// Rich text is stored as JSON text. Shows the letters instead of codes such as \u003C, which nobody can review.
    /// </summary>
    private static string WithoutJsonEscapes(string text)
    {
        if (!text.StartsWith('{') || !text.Contains('\\'))
        {
            return text;
        }

        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { AllowDuplicateProperties = false });
            return JsonSerializer.Serialize(document.RootElement, McpProposalJson.Options);
        }
        catch (JsonException)
        {
            return text;
        }
    }

    private static string FormatNested(JsonNode? node, IReadOnlyDictionary<string, string> names) => node switch
    {
        null => "null",
        JsonArray array => $"[{string.Join(", ", array.Select(item => FormatNested(item, names)))}]",
        JsonObject obj => $"{{ {string.Join(", ", obj.Where(p => p.Value != null).Select(p => $"{p.Key}: {FormatNested(p.Value, names)}"))} }}",
        JsonValue value when value.GetValueKind() == JsonValueKind.String =>
            JsonSerializer.Serialize(WithName(ScalarText(value), names), McpProposalJson.Options),
        JsonValue value => ScalarText(value),
        _ => node.ToJsonString(McpProposalJson.Options)
    };

    private static string WithName(string value, IReadOnlyDictionary<string, string> names) =>
        names.TryGetValue(value, out var name) && !string.IsNullOrWhiteSpace(name) ? $"{value} ({name})" : value;

    private static string ScalarText(JsonValue value)
    {
        switch (value.GetValueKind())
        {
            case JsonValueKind.String:
                return value.ToString();
            case JsonValueKind.True:
                return "true";
            case JsonValueKind.False:
                return "false";
            default:
                var text = value.ToJsonString();
                return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                    ? number.ToString("0.############################", CultureInfo.InvariantCulture)
                    : text;
        }
    }
}
