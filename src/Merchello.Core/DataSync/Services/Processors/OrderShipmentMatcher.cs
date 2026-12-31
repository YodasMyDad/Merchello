using Merchello.Core.Accounting.Models;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shipping.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Finds the existing shipment that each shipment of a file is about.
/// </summary>
internal static class OrderShipmentMatcher
{
    /// <summary>
    /// Returns the existing shipment for each index of <paramref name="incoming"/>. An entry without one is a new shipment.
    /// Returns null when an entry fits several shipments, or several entries fit one, and nothing tells which one it is.
    /// </summary>
    /// <param name="orderLines">The lines of the order. They tell what the items of an entry are, as when a shipment is created.</param>
    /// <param name="firstNumber">
    /// Another tracking number that the file has for the first entry. After an import of the file, the shipment has one of the two.
    /// </param>
    public static Dictionary<int, Shipment>? Match(
        IReadOnlyList<DataSyncFulfillmentEntry> incoming,
        IReadOnlyCollection<Shipment> shipments,
        IReadOnlyCollection<LineItem> orderLines,
        string? firstNumber = null)
    {
        var knownItems = orderLines.Concat(shipments.SelectMany(Items)).ToList();
        var entries = incoming.Select(e => ReadItems(e, knownItems)).ToList();
        var free = shipments.ToList();
        var matches = new Dictionary<int, Shipment>();

        // The strongest evidence goes first for all entries, so that a weak match cannot take the shipment of another entry
        Func<DataSyncFulfillmentEntry, Shipment, bool>[] steps =
        [
            (e, s) => Same(e.ExternalId, ExternalId(s)),
            (e, s) => Same(e.TrackingNumber, s.TrackingNumber),
            (e, s) => ReferenceEquals(e, entries[0]) && Same(firstNumber, s.TrackingNumber) && !HasOtherExternalId(e, s),
            (e, s) => HasSameContent(e, s) && !HasOtherExternalId(e, s),
            (e, s) => HasSameUrl(e, s) && HasListedItems(e, s),
            HasListedItems,
            HasSameUrl,
            (e, s) => IsUntracked(e, s) && CanContain(s, e)
        ];

        // Parcels can share a tracking page, so what is in the parcel says more than its address
        const int firstWeakStep = 5;
        foreach (var (isMatch, step) in steps.Select((s, index) => (s, index)))
        {
            for (var i = 0; i < entries.Count; i++)
            {
                if (matches.ContainsKey(i))
                {
                    continue;
                }

                var candidates = free.Where(s => isMatch(entries[i], s)).ToList();
                if (candidates.Count > 1 && candidates.Where(s => HasSameContent(entries[i], s)).ToList() is { Count: > 0 } narrowed)
                {
                    candidates = narrowed;
                }

                if (candidates.Count == 0)
                {
                    continue;
                }

                // Another entry may fit an untracked shipment just as well
                var hasRival = step >= firstWeakStep &&
                               Enumerable.Range(0, entries.Count).Count(other => !matches.ContainsKey(other) && isMatch(entries[other], candidates[0])) > candidates.Count;
                if (hasRival || candidates.Skip(1).Any(s => !IsInterchangeable(s, candidates[0])))
                {
                    return null;
                }

                matches[i] = candidates[0];
                free.Remove(candidates[0]);
            }
        }

        // The only shipment of the order gets the only tracking number, unless something else was in the parcel
        if (entries.Count == 1 && shipments.Count == 1 && matches.Count == 0 && HasCommonItem(entries[0], free[0]))
        {
            matches[0] = free[0];
        }

        // A single tracking number that no shipment has can be a correction of any of them, or another parcel
        return entries.Count == 1 && matches.Count == 0 && shipments.Count > 1 && !shipments.All(s => HasOtherExternalId(entries[0], s))
            ? null
            : matches;
    }

    public static string? ExternalId(Shipment shipment) =>
        shipment.ExtendedData.TryGetValue(OrderDataSyncProcessor.ExternalFulfillmentIdExtendedDataKey, out var value)
            ? value.UnwrapJsonElement()?.ToString()?.Trim()
            : null;

    /// <summary>
    /// A shipment is created with the order line that has the SKU of an item, or else its name. The same is done here, or the
    /// next import would not know the shipment. Without a tracking number, an item that is not in the order says nothing.
    /// </summary>
    private static DataSyncFulfillmentEntry ReadItems(DataSyncFulfillmentEntry entry, IReadOnlyCollection<LineItem> knownItems) => new()
    {
        ExternalId = entry.ExternalId,
        FulfilledAtUtc = entry.FulfilledAtUtc,
        TrackingNumber = entry.TrackingNumber,
        TrackingUrl = entry.TrackingUrl,
        Items = entry.Items
            .Select(item =>
                knownItems.Any(l => Same(item.Sku, l.Sku)) ? item
                : knownItems.FirstOrDefault(l => Same(item.Name, l.Name)) is { } line ? new DataSyncFulfillmentLineItem { Sku = line.Sku, Name = line.Name, Quantity = item.Quantity }
                : string.IsNullOrWhiteSpace(entry.TrackingNumber) ? null
                : item)
            .OfType<DataSyncFulfillmentLineItem>()
            .ToList()
    };

    private static bool HasOtherExternalId(DataSyncFulfillmentEntry entry, Shipment shipment) =>
        !string.IsNullOrWhiteSpace(ExternalId(shipment)) && !Same(entry.ExternalId, ExternalId(shipment));

    /// <summary>
    /// True when the entry has the date and the items that an export writes for this shipment.
    /// </summary>
    private static bool HasSameContent(DataSyncFulfillmentEntry entry, Shipment shipment) =>
        entry.FulfilledAtUtc is { } date &&
        Math.Abs((date - ShippedAt(shipment)).TotalSeconds) < 1 &&
        HasSameItems(entry, shipment);

    private static bool HasSameItems(DataSyncFulfillmentEntry entry, Shipment shipment) =>
        entry.Items.Select(i => ItemKey(i.Sku, i.Name, i.Quantity)).Order(StringComparer.Ordinal).SequenceEqual(ItemKeys(shipment));

    private static bool HasListedItems(DataSyncFulfillmentEntry entry, Shipment shipment) =>
        IsUntracked(entry, shipment) && entry.Items.Count > 0 && HasSameItems(entry, shipment);

    private static bool HasSameUrl(DataSyncFulfillmentEntry entry, Shipment shipment) =>
        IsUntracked(entry, shipment) && string.IsNullOrWhiteSpace(entry.TrackingNumber) && Same(entry.TrackingUrl, shipment.TrackingUrl);

    private static bool IsUntracked(DataSyncFulfillmentEntry entry, Shipment shipment) =>
        string.IsNullOrWhiteSpace(shipment.TrackingNumber) && !HasOtherExternalId(entry, shipment);

    /// <summary>
    /// True when everything the entry lists is in the shipment, or when one of the two does not tell its items.
    /// </summary>
    private static bool CanContain(Shipment shipment, DataSyncFulfillmentEntry entry)
    {
        var items = Items(shipment);
        return items.Count == 0 || entry.Items.All(e => items.Any(i => IsSameItem(e, i) && i.Quantity >= e.Quantity));
    }

    private static bool HasCommonItem(DataSyncFulfillmentEntry entry, Shipment shipment)
    {
        var items = Items(shipment);
        return items.Count == 0 || entry.Items.Count == 0 || entry.Items.Any(e => items.Any(i => IsSameItem(e, i)));
    }

    private static bool IsSameItem(DataSyncFulfillmentLineItem entryItem, LineItem item) =>
        !string.IsNullOrWhiteSpace(entryItem.Sku) && !string.IsNullOrWhiteSpace(item.Sku)
            ? Same(entryItem.Sku, item.Sku)
            : Same(entryItem.Name, item.Name);

    /// <summary>
    /// True when it makes no difference which of the two is chosen.
    /// </summary>
    private static bool IsInterchangeable(Shipment left, Shipment right) =>
        left.Status == right.Status &&
        ShippedAt(left) == ShippedAt(right) &&
        left.TrackingNumber == right.TrackingNumber &&
        left.TrackingUrl == right.TrackingUrl &&
        left.Carrier == right.Carrier &&
        ExternalId(left) == ExternalId(right) &&
        ItemKeys(left).SequenceEqual(ItemKeys(right));

    private static DateTime ShippedAt(Shipment shipment) => shipment.ShippedDate ?? shipment.DateCreated;

    private static List<LineItem> Items(Shipment shipment) =>
        (shipment.LineItems ?? []).Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom).ToList();

    private static IEnumerable<string> ItemKeys(Shipment shipment) =>
        Items(shipment)
        .Select(li => ItemKey(li.Sku, li.Name, li.Quantity))
        .Order(StringComparer.Ordinal);

    private static string ItemKey(string? sku, string? name, int quantity) =>
        $"{(string.IsNullOrWhiteSpace(sku) ? name : sku)?.Trim().ToUpperInvariant()}|{Math.Max(1, quantity)}";

    private static bool Same(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) && string.Equals(left.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);
}
