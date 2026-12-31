using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// The arguments of a stage tool, or the stored payload made from them, together with which properties were
/// really sent. This is what keeps "not mentioned" apart from "clear this value".
/// Text is trimmed, and blank text counts as null.
/// </summary>
/// <typeparam name="T">Class with one property per argument. Its initial values are the defaults for a new record.</typeparam>
internal sealed class McpProposalArguments<T> where T : class
{
    private readonly JsonObject _sent;

    private McpProposalArguments(T value, JsonObject sent)
    {
        Value = value;
        _sent = sent;
        Ignored = DescribeUnknown(sent, McpProposalJson.ToObject(value));
    }

    public T Value { get; }

    /// <summary>
    /// A note for the reviewer about every argument this action does not know.
    /// </summary>
    public List<string> Ignored { get; }

    public static bool TryRead(
        JsonElement arguments,
        [NotNullWhen(true)] out McpProposalArguments<T>? parsed,
        [NotNullWhen(false)] out string? error)
    {
        parsed = null;
        error = "Arguments are required.";
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        try
        {
            var sent = (JsonObject)McpProposalJson.Clean(JsonObject.Create(arguments))!;
            var value = sent.Deserialize<T>(McpProposalJson.Options);
            if (value == null)
            {
                return false;
            }

            parsed = new McpProposalArguments<T>(value, sent);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            error = $"Invalid arguments: {McpProposalText.OneLine(ex.Message, 300)}";
            return false;
        }
    }

    /// <summary>Whether the property was sent, with a value or as null.</summary>
    public bool Has(string name) => Contains(_sent, name);

    /// <summary>Whether the property was sent as null or as blank text.</summary>
    public bool IsNull(string name) => Has(name) && McpProposalJson.GetProperty(_sent, name) is null;

    /// <summary>The value of the property as it was sent, for <see cref="McpProposalJson.Overlay{T}"/>.</summary>
    public JsonNode? Sent(string name) => McpProposalJson.GetProperty(_sent, name);

    /// <summary>
    /// The first of <paramref name="names"/> that was sent as null, for fields that cannot be cleared.
    /// </summary>
    public string? FirstNull(params string[] names) => names.FirstOrDefault(IsNull);

    /// <summary>
    /// Payload for a change: only what was sent, with the values as they are now in <see cref="Value"/>.
    /// Objects keep only the properties that were sent. Lists replace the current list, so their items are
    /// complete, defaults included.
    /// </summary>
    /// <param name="recordLists">
    /// Lists whose items are changes to existing records. Their items keep only what was sent, like the main record.
    /// </param>
    public JsonObject ToChangePayload(params string[] recordLists)
    {
        var payload = McpProposalJson.ToObject(Value);
        KeepSent(payload, _sent, recordLists);
        return payload;
    }

    /// <summary>
    /// Payload for a new record: every value, defaults included, so the reviewer sees those too.
    /// </summary>
    public JsonObject ToCreatePayload() => WithoutNulls(McpProposalJson.ToObject(Value));

    /// <summary>
    /// Gives the items of a record list that have no id, so the ones that will be created, all their values,
    /// defaults included. Items with an id stay changes.
    /// </summary>
    public void CompleteNewRecords(JsonObject payload, string recordList)
    {
        if (payload[recordList] is not JsonArray items ||
            McpProposalJson.ToObject(Value)[recordList] is not JsonArray completeItems)
        {
            return;
        }

        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is JsonObject item && item["id"] is null && completeItems[i] is JsonObject complete)
            {
                items[i] = WithoutNulls(complete);
            }
        }
    }

    private static JsonObject WithoutNulls(JsonObject source)
    {
        var copy = source.DeepClone().AsObject();
        foreach (var name in copy.Where(p => p.Value is null).Select(p => p.Key).ToList())
        {
            copy.Remove(name);
        }

        return copy;
    }

    private static void KeepSent(JsonObject payload, JsonObject sent, string[] recordLists)
    {
        foreach (var (name, value) in payload.ToList())
        {
            if (!Contains(sent, name))
            {
                payload.Remove(name);
                continue;
            }

            var sentValue = McpProposalJson.GetProperty(sent, name);
            if (value is JsonObject child && sentValue is JsonObject sentChild)
            {
                KeepSent(child, sentChild, recordLists);
            }
            else if (value is JsonArray items && sentValue is JsonArray sentItems && recordLists.Contains(name))
            {
                foreach (var (item, sentItem) in items.OfType<JsonObject>().Zip(sentItems.OfType<JsonObject>()))
                {
                    KeepSent(item, sentItem, recordLists);
                }
            }
        }
    }

    /// <summary>
    /// One note per place where the assistant sent fields that do not exist. Their names are text of the assistant.
    /// </summary>
    private static List<string> DescribeUnknown(JsonObject sent, JsonObject known)
    {
        const int maxNames = 5;
        const int maxPlaces = 10;
        var unknown = new List<(string Place, string Name)>();
        CollectUnknown(sent, known, string.Empty, unknown);
        var places = unknown.GroupBy(u => u.Place, u => u.Name).ToList();
        var notes = places
            .Take(maxPlaces)
            .Select(p => $"The assistant sent {(p.Count() == 1 ? "a field that is" : "fields that are")} not supported " +
                         $"{(p.Key.Length == 0 ? "here" : $"in {p.Key}")}, so nothing was done with {(p.Count() == 1 ? "it. It called this field" : "them. It called these fields")} " +
                         $"{McpProposalText.QuoteAll(p, maxNames, McpProposalText.MaxNameLength)}.")
            .ToList();
        if (places.Count > maxPlaces)
        {
            notes.Add($"There are fields that are not supported in {places.Count - maxPlaces} more places. Nothing was done with them.");
        }

        return notes;
    }

    private static void CollectUnknown(JsonNode? sent, JsonNode? known, string path, List<(string Place, string Name)> unknown)
    {
        switch (sent, known)
        {
            case (JsonObject sentObject, JsonObject knownObject):
                foreach (var (name, value) in sentObject)
                {
                    if (Contains(knownObject, name))
                    {
                        var childPath = path.Length == 0 ? name : $"{path}.{name}";
                        CollectUnknown(value, McpProposalJson.GetProperty(knownObject, name), childPath, unknown);
                    }
                    else
                    {
                        unknown.Add((path, name));
                    }
                }
                break;
            case (JsonArray sentArray, JsonArray knownArray):
                for (var i = 0; i < sentArray.Count && i < knownArray.Count; i++)
                {
                    CollectUnknown(sentArray[i], knownArray[i], $"{path}[{i}]", unknown);
                }
                break;
        }
    }

    private static bool Contains(JsonObject source, string name) =>
        source.ContainsKey(name) ||
        source.Any(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase));
}
