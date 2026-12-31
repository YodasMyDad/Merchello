namespace Merchello.Core.DataSync.Models;

/// <summary>
/// Reads cells with a comma-separated list of names, such as tags and collections.
/// </summary>
public static class DataSyncNameList
{
    /// <summary>
    /// Splits the list. A name may itself contain a comma, so names that already exist are recognised as a whole.
    /// </summary>
    public static List<string> Parse(string? cell, IEnumerable<string> knownNames)
    {
        var parts = Split(DataSyncCellComparer.Normalize(cell));
        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in knownNames.Where(n => n.Contains(',')))
        {
            known.TryAdd(string.Join(',', Split(DataSyncCellComparer.Normalize(name))), name);
        }

        List<string> names = [];
        for (var start = 0; start < parts.Length;)
        {
            var length = known.Count == 0 ? 1 : parts.Length - start;
            string? whole = null;
            while (length > 1 && !known.TryGetValue(string.Join(',', parts, start, length), out whole))
            {
                length--;
            }

            names.Add(whole ?? parts[start]);
            start += length;
        }

        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool HasSameNames(IEnumerable<string> left, IEnumerable<string> right) =>
        left.Select(DataSyncCellComparer.Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase)
            .SetEquals(right.Select(DataSyncCellComparer.Normalize));

    private static string[] Split(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
