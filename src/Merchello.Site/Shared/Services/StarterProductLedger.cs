using Umbraco.Cms.Core.Services;

namespace Merchello.Site.Shared.Services;

/// <summary>
/// Remembers, across restarts, which products the sample data made and nobody has changed since. Only those may get a
/// bundled photo. A product that is not in here is the merchant's, whatever its name or SKU.
/// </summary>
public class StarterProductLedger(IKeyValueService keyValueService)
{
    private const string KeyPrefix = "Merchello.Site.StarterProduct.";
    private const string WaitingPrefix = "waiting:";
    private const string Closed = "closed";

    /// <summary>
    /// Always looks in the database, because another server may have installed the sample data. That is one query for a
    /// handful of short rows.
    /// </summary>
    public bool MayHaveWaitingProducts => GetWaiting().Count > 0;

    /// <summary>Adds a product that the sample data has just made, with the default variant it chose.</summary>
    public void Add(Guid productRootId, Guid? defaultVariantId) =>
        keyValueService.SetValue(KeyPrefix + productRootId, Waiting(defaultVariantId));

    /// <summary>Notes the default variant again while the sample data is still building the product.</summary>
    public void Update(Guid productRootId, Guid? defaultVariantId)
    {
        if (GetWaitingValue(productRootId) != null)
        {
            Add(productRootId, defaultVariantId);
        }
    }

    /// <summary>The starter products that have no photos yet and that nobody has saved.</summary>
    public List<Guid> GetWaiting() =>
        (keyValueService.FindByKeyPrefix(KeyPrefix) ?? new Dictionary<string, string?>())
        .Where(entry => IsWaiting(entry.Value))
        .Select(entry => Guid.Parse(entry.Key[KeyPrefix.Length..]))
        .ToList();

    /// <summary>
    /// Closes a product for good and says whether it may get its photos: only when nobody has changed it.
    /// Choosing another default variant is a change too, but one that sends no notification, so it is checked here.
    /// </summary>
    public bool TryTake(Guid productRootId, Guid? defaultVariantId) =>
        Close(productRootId) == Waiting(defaultVariantId);

    /// <summary>Closes a product for good. Returns what was noted about it, or null when it was not waiting.</summary>
    public string? Close(Guid productRootId)
    {
        // Read first: this runs on every product save, and writing takes a lock
        var value = GetWaitingValue(productRootId);
        return value != null && keyValueService.TrySetValue(KeyPrefix + productRootId, value, Closed) ? value : null;
    }

    private string? GetWaitingValue(Guid productRootId)
    {
        var value = keyValueService.GetValue(KeyPrefix + productRootId);
        return IsWaiting(value) ? value : null;
    }

    private static bool IsWaiting(string? value) => value?.StartsWith(WaitingPrefix, StringComparison.Ordinal) == true;

    private static string Waiting(Guid? defaultVariantId) => WaitingPrefix + defaultVariantId;
}
