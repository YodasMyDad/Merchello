using System.Text.Json;

namespace Merchello.Core.Shared.Helpers;

/// <summary>
/// Extended data is saved as one value, so whoever read it a while ago would undo what others saved there since. This
/// writes only what really changed.
/// </summary>
internal static class ExtendedDataMerger
{
    /// <summary>
    /// Makes the changes between <paramref name="before"/> and <paramref name="after"/> in a copy of <paramref name="current"/>.
    /// </summary>
    internal static Dictionary<string, object> Merge(
        Dictionary<string, object> current,
        Dictionary<string, object> before,
        Dictionary<string, object> after)
    {
        var merged = new Dictionary<string, object>(current);
        foreach (var key in before.Keys.Where(key => !after.ContainsKey(key)))
        {
            merged.Remove(key);
        }

        foreach (var (key, value) in after.Where(item => !before.TryGetValue(item.Key, out var old) || !IsSame(old, item.Value)))
        {
            merged[key] = value;
        }

        return merged;
    }

    private static bool IsSame(object first, object second) =>
        string.Equals(JsonSerializer.Serialize(first), JsonSerializer.Serialize(second), StringComparison.Ordinal);
}
