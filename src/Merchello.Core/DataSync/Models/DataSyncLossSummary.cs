using Merchello.Core.DataSync.Dtos;

namespace Merchello.Core.DataSync.Models;

/// <summary>
/// Counts what an import clears and removes, for the preview, the result and the history.
/// </summary>
public sealed record DataSyncLossSummary(IReadOnlyList<DataSyncValuesToClearDto> Values, IReadOnlyList<DataSyncRecordsToRemoveDto> Removals)
{
    public int ValueCount => Values.Sum(v => v.Count);
    public int RemovalCount => Removals.Sum(r => r.Count);
    public bool IsEmpty => Values.Count == 0 && Removals.Count == 0;

    /// <summary>
    /// For example "12 value(s) (Vendor (9), Tags (3)) and 3 variant(s)".
    /// </summary>
    public string Describe() =>
        string.Join(" and ", new[]
        {
            Values.Count == 0 ? null : $"{ValueCount} value(s) ({string.Join(", ", Values.Select(v => $"{v.Column} ({v.Count})"))})",
            Removals.Count == 0 ? null : string.Join(", ", Removals.Select(r => $"{r.Count} {Name(r.Kind)}"))
        }.OfType<string>());

    internal static DataSyncLossSummary Create(IEnumerable<DataSyncImportLoss> losses)
    {
        var list = losses.ToList();
        return new DataSyncLossSummary(
            list.Where(l => l.Column != null)
                .GroupBy(l => l.Column!, StringComparer.OrdinalIgnoreCase)
                .Select(g => new DataSyncValuesToClearDto { Column = g.Key, Count = g.Count() })
                .OrderByDescending(v => v.Count)
                .ThenBy(v => v.Column, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            list.Where(l => l.RemovalKind != null)
                .GroupBy(l => l.RemovalKind!.Value)
                .OrderBy(g => g.Key)
                .Select(g => new DataSyncRecordsToRemoveDto { Kind = g.Key, Count = g.Count() })
                .ToList());
    }

    private static string Name(DataSyncRemovalKind kind) => kind switch
    {
        DataSyncRemovalKind.Variant => "variant(s)",
        DataSyncRemovalKind.Picture => "picture(s)",
        DataSyncRemovalKind.Rate => "rate(s)",
        DataSyncRemovalKind.ExcludedRegion => "excluded region(s)",
        _ => $"{kind}(s)"
    };
}
