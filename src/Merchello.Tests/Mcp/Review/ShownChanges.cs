using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Merchello.Core.Mcp.Proposals;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// The changes a reviewer saw, and whether they tell of a change in the database.
/// </summary>
/// <param name="items">The list of changes.</param>
/// <param name="knownValues">Ids of the new records, and values that the reviewer typed.</param>
/// <param name="changedRecords">Ids of the existing records that the proposal is about.</param>
/// <param name="technicalNames">Names inside JSON columns that are not reported.</param>
/// <param name="storeId">The store of the proposal. The review screen names it above the list.</param>
internal sealed class ShownChanges(
    IReadOnlyList<McpProposalChangeItem> items,
    IReadOnlySet<string> knownValues,
    IReadOnlySet<string> changedRecords,
    IReadOnlySet<string> technicalNames,
    Guid? storeId)
{
    private readonly string _newText = string.Join('\n', items.Select(i => $"{i.Entity}\n{i.NewValue}\n{i.Note}"));
    private readonly string _oldText = string.Join('\n', items.Select(i => $"{i.Entity}\n{i.OldValue}"));

    /// <summary>
    /// The changes in the database that the list does not tell, and the listed values that are not in the database.
    /// </summary>
    public List<string> FindDifferences(IReadOnlyList<DatabaseChange> changes)
    {
        // The only variant of a product is always its default
        var newVariants = changes.Count(c => c is { Table: "merchelloProducts", Column: "Default", Kind: "insert" });
        changes = changes.Where(c => newVariants != 1 || c is not { Table: "merchelloProducts", Column: "Default", Kind: "insert", NewText: "true" }).ToList();

        var differences = changes.Where(c => !Tell(c)).Select(c => $"not listed: {c}").ToList();

        // A number or yes/no says nothing about its record, so three changed rows need three listed changes
        differences.AddRange(changes
            .Where(c => c.Column != DatabaseChange.Link && !IsNothing(c.NewText) && !IsDistinctive(c.NewText!, c.Type) && TryReadJson(c.NewText) == null && !McpProposalColumnNames.IsDerived(c))
            .GroupBy(c => (c.Table, c.Column, Value: StockAdded(c)?.ToString(CultureInfo.InvariantCulture) ?? c.NewText!))
            .Where(g => g.Count() > Mentions([g.Key.Column, .. McpProposalColumnNames.ShownAs(g.First())], g.Key.Value))
            .Select(g => $"listed less than {g.Count()} times: {g.First()}"));

        // Every listed value of a new record has to be in one of the new rows
        var saved = changes.Where(c => c.Kind == "insert").SelectMany(NamedValues).ToList();
        differences.AddRange(items
            .Where(i => i.Operation == "create" && i.NewValue != null)
            .GroupBy(i => (Field: i.Field.Split('.')[^1], Value: i.NewValue!))
            .Where(g => saved.Count(v => v.Name.Equals(g.Key.Field, StringComparison.OrdinalIgnoreCase)) >= g.Count() &&
                        saved.Count(v => v.Name.Equals(g.Key.Field, StringComparison.OrdinalIgnoreCase) && ((v.IsEnum && !decimal.TryParse(g.Key.Value, out _)) || SameValue(v.Value, g.Key.Value))) < g.Count())
            .Select(g => $"not saved as listed: {g.First().Entity}/{g.Key.Field} {g.Key.Value} ({g.Count()} times)"));
        return differences;
    }

    private int Mentions(IReadOnlyList<string> names, string value) => items.Sum(i =>
        HasName(i, names) && (Contains(i.NewValue, value) || Contains(i.Note, value))
            ? 1
            : names.Sum(name => Regex.Count(i.NewValue ?? string.Empty, $"\\b{Regex.Escape($"{name}: {value}")}\\b", RegexOptions.IgnoreCase)));

    /// <summary>The columns of a new row, under each name they can have in the list. For JSON also the values inside.</summary>
    private static IEnumerable<(string Name, string? Value, bool IsEnum)> NamedValues(DatabaseChange change)
    {
        foreach (var name in McpProposalColumnNames.ShownAs(change).Append(change.Column))
        {
            yield return (name, change.NewText, change.Type.IsEnum);
        }

        foreach (var (path, value) in Leaves(TryReadJson(change.NewText)))
        {
            // JSON has the number of an enum
            yield return (path.Split('.')[^1], value, int.TryParse(value, out _));
        }
    }

    /// <summary>The listed amount that explains the new stock, for a change that is added to the stock.</summary>
    private int? StockAdded(DatabaseChange change)
    {
        if (change is not { Column: "Stock", Kind: "update" } || items.All(i => i.Field != "StockAdded"))
        {
            return null;
        }

        return int.Parse(change.NewText!, CultureInfo.InvariantCulture) - int.Parse(change.OldText!, CultureInfo.InvariantCulture);
    }

    private static bool SameValue(string? stored, string listed) =>
        decimal.TryParse(stored, NumberStyles.Any, CultureInfo.InvariantCulture, out var a) && decimal.TryParse(listed, NumberStyles.Any, CultureInfo.InvariantCulture, out var b)
            ? a == b
            : string.IsNullOrEmpty(stored) || Contains(listed, stored) || Contains(stored, listed);

    private bool Tell(DatabaseChange change)
    {
        if (change.Column == DatabaseChange.Link)
        {
            var text = change.Kind == "insert" ? _newText : _oldText;
            return (change.OldText ?? change.NewText)!.Split('|').All(key => knownValues.Contains(key) || changedRecords.Contains(key) || Contains(text, key));
        }

        if (change is { Column: "StoreId", Kind: "insert" })
        {
            return change.NewText == null || change.NewText == storeId?.ToString("D");
        }

        if (StockAdded(change) is { } added && items.Any(i => i.Field == "StockAdded" && i.NewValue == added.ToString(CultureInfo.InvariantCulture)))
        {
            return true;
        }

        if (McpProposalColumnNames.IsDerived(change))
        {
            return true;
        }

        if (change is { IsOptionalReference: true, NewText: not null })
        {
            // The id of a new record cannot be listed, but the reference itself has to be
            string[] fields = [change.Column, change.Column[..^2], .. McpProposalColumnNames.ShownAs(change)];
            return items.Any(i => HasName(i, fields) && (Contains(i.NewValue, change.NewText) || knownValues.Contains(change.NewText)));
        }

        var shownAs = McpProposalColumnNames.ShownAs(change);
        if (TryReadJson(change.OldText) is var oldJson && TryReadJson(change.NewText) is var newJson && (oldJson ?? newJson) != null)
        {
            var before = Leaves(oldJson).ToDictionary();
            var after = Leaves(newJson).ToDictionary();
            return before.Keys.Union(after.Keys).All(path =>
            {
                var oldText = before.GetValueOrDefault(path);
                var newText = after.GetValueOrDefault(path);
                var name = path.Split('.', '[')[^1].TrimEnd(']');
                return oldText == newText || technicalNames.Contains(name) ||
                       McpProposalColumnNames.IsDerived(change with { Column = $"{change.Column}.{name}", OldText = oldText, NewText = newText }) || TellValue(change.Kind, oldText, newText, typeof(string), [name, .. shownAs]);
            });
        }

        // A row that belongs to one of the changed records
        return (change is { Kind: "insert", NewText: not null } && changedRecords.Contains(change.NewText)) ||
               TellValue(change.Kind, change.OldText, change.NewText, change.Type, [change.Column, .. shownAs]);
    }

    private bool TellValue(string kind, string? oldText, string? newText, Type type, IReadOnlyList<string> names)
    {
        if (IsNothing(newText))
        {
            // A value that a new record does not have is nothing to report. A value that goes away is.
            return kind == "insert" || IsNothing(oldText) ||
                   items.Any(i => HasName(i, names) && Contains(i.OldValue, oldText!)) ||
                   (IsDistinctive(oldText!, type) && Contains(_oldText, oldText!));
        }

        return knownValues.Contains(newText!) ||
               items.Any(i => HasName(i, names) && (Contains(i.NewValue, newText!) || Contains(i.Note, newText!))) ||
               items.Any(i => names.Any(name => Contains(i.NewValue, $"{name}: {newText}") || Contains(i.NewValue, $"{name}: \"{newText}"))) ||
               (IsDistinctive(newText!, type) && Contains(_newText, newText!));
    }

    /// <summary>Text and ids say what they are. A number or yes/no only means something next to its field.</summary>
    private static bool IsDistinctive(string text, Type type) =>
        (type == typeof(string) && text.Length > 2 && !decimal.TryParse(text, out _) && text is not ("true" or "false")) ||
        type == typeof(Guid) || type == typeof(DateTime);

    private static bool HasName(McpProposalChangeItem item, IReadOnlyList<string> names) =>
        names.Any(name => item.Field.Split('.')[^1].Equals(name, StringComparison.OrdinalIgnoreCase));

    private static bool Contains(string? text, string part) =>
        text != null && (text.Contains(part, StringComparison.OrdinalIgnoreCase) ||
                         text.Contains(JsonSerializer.Serialize(part).Trim('"'), StringComparison.OrdinalIgnoreCase));

    private static bool IsNothing(string? text) =>
        text is null or "" or "0" or "false" or "null" or "[]" or "{}" or "00000000-0000-0000-0000-000000000000";

    private static JsonNode? TryReadJson(string? text)
    {
        if (text is not ['{' or '[', ..])
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IEnumerable<KeyValuePair<string, string?>> Leaves(JsonNode? node, string path = "") => node switch
    {
        null => [],
        JsonObject obj => obj.SelectMany(p => Leaves(p.Value, $"{path}.{p.Key}")),
        JsonArray array => array.SelectMany((item, i) => Leaves(item, $"{path}[{i}]")),
        JsonValue value when value.GetValueKind() == JsonValueKind.Number =>
            [new(path, value.GetValue<JsonElement>().GetDecimal().ToString("0.############", CultureInfo.InvariantCulture))],
        // Rules are stored as JSON text inside JSON
        _ when TryReadJson(node.ToString()) is { } inner => Leaves(inner, path),
        _ => [new(path, node.ToString() is var text && text is "True" or "False" ? text.ToLowerInvariant() : node.ToString())]
    };
}
