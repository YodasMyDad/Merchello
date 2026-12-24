namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Collects what an import does to one list of a shipping option (rates, tiers or excluded regions). Entries the file
/// does not change stay the same objects, in the same order.
/// </summary>
/// <param name="keepUnlisted">Decides about an entry that no row is about. Asked after all rows were read.</param>
internal sealed class ShippingEntryChanges<T>(List<T> current, Func<T, bool> keepUnlisted) where T : class
{
    private readonly Dictionary<T, T> _listed = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<T> _replaced = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, T> _added = [];

    public List<T> Current => current;

    /// <param name="existing">The entry the row is about, or null for a new one.</param>
    /// <param name="key">Tells new entries apart, so that a repeated row does not add another one.</param>
    public void Set(T? existing, T entry, object key)
    {
        if (existing != null)
        {
            _listed[existing] = entry;
        }
        else
        {
            _added[key] = entry;
        }
    }

    /// <summary>
    /// For an entry that the row turns into an entry of another list.
    /// </summary>
    public void Replace(T existing) => _replaced.Add(existing);

    public IReadOnlyCollection<T> Added => _added.Values;

    public List<T> Result =>
        [.. current.Where(c => !_replaced.Contains(c) && (_listed.ContainsKey(c) || keepUnlisted(c))).Select(c => _listed.GetValueOrDefault(c) ?? c), .. _added.Values];

    public bool HasChanges => !Result.SequenceEqual(current, ReferenceEqualityComparer.Instance);
}
