using System.Text.Json;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services;

namespace Merchello.Core.Fulfilment.Services;

/// <summary>
/// Which order lines each parcel of an order holds, and what it took from stock. What a parcel took is written down with
/// it when it is recorded and never worked out again: goods that have left are history, whatever happens to the product,
/// the bundle or the order line later. Only goods that a parcel still misses are looked for again, for example when the
/// parcel that it replaces is cancelled after it was reported.
/// </summary>
internal static class OrderParcels
{
    public const string BundleComponentsKey = "Fulfilment:ExplodedBundleComponents";

    private const string GoodsKey = "Fulfilment:ParcelGoods";

    private const string CancelledByProviderKey = "Fulfilment:CancelledByProvider";

    private sealed class ParcelGoods
    {
        /// <summary>
        /// The provider named no items: the parcel holds whatever is in no other parcel.
        /// </summary>
        public bool HoldsTheRest { get; set; }

        /// <summary>
        /// What the provider said is in the parcel, per SKU.
        /// </summary>
        public Dictionary<string, int> Reported { get; set; } = [];

        /// <summary>
        /// How much of it has been matched with goods of the order.
        /// </summary>
        public Dictionary<string, int> Matched { get; set; } = [];

        /// <summary>
        /// The goods of the order it holds, per line and product (see <see cref="BuildKey"/>).
        /// </summary>
        public Dictionary<string, int> Taken { get; set; } = [];

        public int GetMissing(string? sku) => sku?.Trim() is { } key
            ? Math.Max(0, Reported.GetValueOrDefault(key) - Matched.GetValueOrDefault(key))
            : 0;
    }

    /// <summary>
    /// Records what the provider said is in the parcel.
    /// </summary>
    /// <remarks>
    /// Goods do not leave a parcel that has been sent, so a repeated report can only add to it. ShipBob's quantities are
    /// worked out from all parcels, and look smaller while a parcel and its replacement both count.
    /// </remarks>
    public static void RememberContents(Shipment parcel, IReadOnlyList<FulfilmentShippedItem>? items)
    {
        var goods = ReadGoods(parcel) ?? new ParcelGoods();
        if (goods.Taken.Count > 0 && goods.Reported.Count == 0)
        {
            // It got everything that was in no other parcel, which is all it can hold.
            return;
        }

        goods.HoldsTheRest = items is not { Count: > 0 };
        foreach (var group in (items ?? [])
            .Where(item => !string.IsNullOrWhiteSpace(item.Sku) && item.QuantityShipped > 0)
            .GroupBy(item => item.Sku.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            goods.Reported[group.Key] = Math.Max(goods.Reported.GetValueOrDefault(group.Key), group.Sum(item => item.QuantityShipped));
        }

        parcel.ExtendedData[GoodsKey] = JsonSerializer.Serialize(goods);
    }

    /// <summary>
    /// Whether the parcel has a record of its goods. Parcels made by staff, or recorded by an earlier version, have none:
    /// their lines say what they hold, and are left as they are.
    /// </summary>
    public static bool HasContents(Shipment parcel) => parcel.ExtendedData.ContainsKey(GoodsKey);

    /// <summary>
    /// Gives the parcels the goods of the order that they still miss, the oldest parcel first. Together they never get more
    /// than was ordered, and no parcel loses what it has.
    /// </summary>
    /// <param name="takenByStatus">
    /// What a "shipped" status took from stock before the parcels were known. A product can be on several lines: the parcels
    /// explain those goods first, so that the same goods are not taken once more for another line.
    /// </param>
    public static void AssignLines(
        Order order,
        IReadOnlyList<LineItem> orderLines,
        Dictionary<Guid, List<BundlePart>> bundles,
        Dictionary<string, int> takenByStatus)
    {
        var parcels = GetActive(order)
            .OrderBy(parcel => parcel.DateCreated)
            .ThenBy(parcel => parcel.ProviderShipmentId, StringComparer.Ordinal)
            .ToList();
        var taken = parcels
            .SelectMany(parcel => GetGoods(parcel, orderLines, bundles))
            .GroupBy(goods => (goods.LineId, goods.ProductId))
            .ToDictionary(group => group.Key, group => group.Sum(goods => goods.Quantity));

        foreach (var (parcel, goods) in parcels
            .Select(parcel => (Parcel: parcel, Goods: ReadGoods(parcel)))
            .OrderBy(x => x.Goods?.HoldsTheRest == true))
        {
            if (goods != null)
            {
                Fill(parcel, goods, orderLines, bundles, takenByStatus, taken);
            }
        }

        AssignBundles(parcels, orderLines, bundles);
    }

    /// <summary>
    /// What the active parcels took from stock, per line and product, with bundles split into their components.
    /// </summary>
    public static Dictionary<string, int> GetTaken(Order order, IReadOnlyList<LineItem> orderLines, Dictionary<Guid, List<BundlePart>> bundles) =>
        GetActive(order)
            .SelectMany(parcel => GetTaken(parcel, orderLines, bundles))
            .GroupBy(taken => taken.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Sum(taken => taken.Value), StringComparer.Ordinal);

    /// <summary>
    /// What one parcel took from stock. Lines whose stock could not be taken do not count.
    /// </summary>
    public static Dictionary<string, int> GetTaken(Shipment parcel, IReadOnlyList<LineItem> orderLines, Dictionary<Guid, List<BundlePart>> bundles)
    {
        var notTaken = ReadJson<HashSet<Guid>>(parcel, ShipmentService.UnallocatedLineItemIdsExtendedDataKey) ?? [];
        return GetGoods(parcel, orderLines, bundles)
            .Where(goods => goods.ProductId != Guid.Empty && !notTaken.Contains(goods.LineId))
            .GroupBy(goods => BuildKey(goods.LineId, goods.ProductId), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Sum(goods => goods.Quantity), StringComparer.Ordinal);
    }

    /// <summary>
    /// What the active parcels hold without having taken it from stock.
    /// </summary>
    public static Dictionary<string, int> GetNotTaken(Order order, IReadOnlyList<LineItem> orderLines, Dictionary<Guid, List<BundlePart>> bundles) =>
        GetActive(order)
            .SelectMany(parcel =>
            {
                var notTaken = ReadJson<HashSet<Guid>>(parcel, ShipmentService.UnallocatedLineItemIdsExtendedDataKey) ?? [];
                return GetGoods(parcel, orderLines, bundles).Where(goods => goods.ProductId != Guid.Empty && notTaken.Contains(goods.LineId));
            })
            .GroupBy(goods => BuildKey(goods.LineId, goods.ProductId), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Sum(goods => goods.Quantity), StringComparer.Ordinal);

    /// <summary>
    /// How many of each part of a bundle the parcels hold, by line. Cancelled parcels do not add up, because another parcel
    /// may have replaced them.
    /// </summary>
    public static Dictionary<Guid, Dictionary<Guid, int>> GetSentParts(Order order)
    {
        Dictionary<Guid, Dictionary<Guid, int>> sent = [];
        foreach (var parcel in (order.Shipments ?? []).OrderBy(parcel => parcel.Status == ShipmentStatus.Cancelled))
        {
            foreach (var (lineId, parts) in ReadComponents(parcel) ?? [])
            {
                var forLine = sent.TryGetValue(lineId, out var known) ? known : sent[lineId] = [];
                foreach (var (productId, quantity) in parts.Where(part => part.Value > 0))
                {
                    var before = forLine.GetValueOrDefault(productId);
                    forLine[productId] = parcel.Status == ShipmentStatus.Cancelled ? Math.Max(before, quantity) : before + quantity;
                }
            }
        }

        return sent;
    }

    /// <summary>
    /// Records that the parcel took nothing from stock for these lines, so cancelling it gives nothing back for them.
    /// </summary>
    public static void MarkNotTaken(Shipment parcel, IEnumerable<Guid> lineIds)
    {
        var notTaken = ReadJson<HashSet<Guid>>(parcel, ShipmentService.UnallocatedLineItemIdsExtendedDataKey) ?? [];
        notTaken.UnionWith(lineIds);
        parcel.ExtendedData[ShipmentService.UnallocatedLineItemIdsExtendedDataKey] = JsonSerializer.Serialize(notTaken);
    }

    /// <summary>
    /// Records that the provider itself cancelled the parcel. One that was only cancelled in Merchello may still be there.
    /// </summary>
    public static void MarkCancelledByProvider(Shipment parcel)
    {
        if (!IsCancelledByProvider(parcel.ExtendedData))
        {
            parcel.ExtendedData[CancelledByProviderKey] = true;
        }
    }

    public static bool IsCancelledByProvider(IReadOnlyDictionary<string, object> parcelData) =>
        parcelData.GetValueOrDefault(CancelledByProviderKey)?.UnwrapJsonElement() is true;

    /// <summary>
    /// Whether goods of the order have left, even when no line, such as a bundle in several parcels, is complete.
    /// </summary>
    public static bool HasLeft(Shipment parcel) =>
        parcel.Status is ShipmentStatus.Shipped or ShipmentStatus.Delivered &&
        (parcel.LineItems is { Count: > 0 } || ReadComponents(parcel) is { Count: > 0 });

    /// <summary>
    /// Whether the provider named goods for which the order has no room left: the other parcels hold them.
    /// </summary>
    public static bool IsSurplus(Shipment parcel) =>
        ReadGoods(parcel) is { Taken.Count: 0, Reported.Count: > 0 };

    public static string BuildKey(Guid lineId, Guid productId) => $"{lineId:N}:{productId:N}";

    public static (Guid LineId, Guid ProductId) ParseKey(string key) =>
        (Guid.ParseExact(key[..32], "N"), Guid.ParseExact(key[33..], "N"));

    private static IEnumerable<Shipment> GetActive(Order order) =>
        (order.Shipments ?? []).Where(parcel => parcel.Status != ShipmentStatus.Cancelled);

    private static void Fill(
        Shipment parcel,
        ParcelGoods goods,
        IReadOnlyList<LineItem> orderLines,
        Dictionary<Guid, List<BundlePart>> bundles,
        Dictionary<string, int> takenByStatus,
        Dictionary<(Guid LineId, Guid ProductId), int> taken)
    {
        var components = ReadComponents(parcel) ?? [];
        var hasNewGoods = false;
        var onlyTakenByStatus = takenByStatus.Count > 0;
        if (onlyTakenByStatus)
        {
            TakeLines();
            TakeParts();
            onlyTakenByStatus = false;
        }

        TakeLines();
        TakeParts();
        if (!hasNewGoods)
        {
            return;
        }

        // "Everything else" was true at this moment. It must not grow when another parcel is cancelled later.
        goods.HoldsTheRest = false;
        parcel.ExtendedData[GoodsKey] = JsonSerializer.Serialize(goods);
        if (components.Count > 0)
        {
            parcel.ExtendedData[BundleComponentsKey] = JsonSerializer.Serialize(components);
        }

        // Goods that are ordered as such come first, then those that are ordered as part of a bundle.
        void TakeLines()
        {
            foreach (var line in orderLines)
            {
                var bundle = GetBundle(line, bundles);
                if (bundle != null && onlyTakenByStatus)
                {
                    // A whole bundle is matched at once, so it cannot be taken in part here.
                    continue;
                }

                var wanted = goods.HoldsTheRest ? line.Quantity : goods.GetMissing(line.Sku);
                var given = bundle == null
                    ? Take(line, line.ProductId ?? Guid.Empty, line.Quantity, wanted)
                    : bundle.Max(part => TakePart(line, part, wanted * part.Quantity) / part.Quantity);
                if (bundle == null && given > 0)
                {
                    var known = parcel.LineItems.Where(x => x.Id == line.Id).Sum(x => x.Quantity);
                    parcel.LineItems =
                    [
                        .. parcel.LineItems.Where(x => x.Id != line.Id),
                        LineItemFactory.CreateShipmentTrackingLineItem(line, known + given)
                    ];
                }

                Match(line.Sku, given);
            }
        }

        void TakeParts()
        {
            foreach (var line in goods.HoldsTheRest ? [] : orderLines)
            {
                foreach (var part in GetBundle(line, bundles) ?? [])
                {
                    Match(part.Sku, TakePart(line, part, goods.GetMissing(part.Sku)));
                }
            }
        }

        int Take(LineItem line, Guid productId, int ordered, int wanted)
        {
            var key = BuildKey(line.Id, productId);
            var available = onlyTakenByStatus ? Math.Min(ordered, takenByStatus.GetValueOrDefault(key)) : ordered;
            var given = Math.Min(Math.Max(0, wanted), Math.Max(0, available - taken.GetValueOrDefault((line.Id, productId))));
            if (given > 0)
            {
                hasNewGoods = true;
                taken[(line.Id, productId)] = taken.GetValueOrDefault((line.Id, productId)) + given;
                goods.Taken[key] = goods.Taken.GetValueOrDefault(key) + given;
            }

            return given;
        }

        int TakePart(LineItem line, BundlePart part, int wanted)
        {
            var given = Take(line, part.ProductId, line.Quantity * part.Quantity, wanted);
            if (given > 0)
            {
                if (!components.TryGetValue(line.Id, out var forLine))
                {
                    components[line.Id] = forLine = [];
                }

                forLine[part.ProductId] = forLine.GetValueOrDefault(part.ProductId) + given;
            }

            return given;
        }

        void Match(string? sku, int quantity)
        {
            if (!goods.HoldsTheRest && quantity > 0 && sku?.Trim() is { } key)
            {
                goods.Matched[key] = goods.Matched.GetValueOrDefault(key) + quantity;
            }
        }
    }

    /// <summary>
    /// Gives each bundle line to the parcel that completes it: a bundle has been sent when all of its components have.
    /// </summary>
    private static void AssignBundles(IReadOnlyList<Shipment> parcels, IReadOnlyList<LineItem> orderLines, Dictionary<Guid, List<BundlePart>> bundles)
    {
        foreach (var line in orderLines)
        {
            if (GetBundle(line, bundles) is not { } bundle)
            {
                continue;
            }

            var sent = new Dictionary<Guid, int>();
            var complete = 0;
            foreach (var parcel in parcels)
            {
                var components = ReadComponents(parcel)?.GetValueOrDefault(line.Id);
                if (components == null || !HasContents(parcel))
                {
                    var whole = (parcel.LineItems ?? []).Where(x => x.Id == line.Id).Sum(x => x.Quantity);
                    complete += whole;
                    components ??= bundle.ToDictionary(part => part.ProductId, part => whole * part.Quantity);
                }

                foreach (var (componentId, quantity) in components)
                {
                    sent[componentId] = sent.GetValueOrDefault(componentId) + quantity;
                }

                if (!HasContents(parcel))
                {
                    continue;
                }

                var completedHere = Math.Max(0, bundle.Min(part => sent.GetValueOrDefault(part.ProductId) / part.Quantity) - complete);
                complete += completedHere;

                parcel.LineItems = (parcel.LineItems ?? []).Where(x => x.Id != line.Id).ToList();
                if (completedHere > 0)
                {
                    parcel.LineItems.Add(LineItemFactory.CreateShipmentTrackingLineItem(line, completedHere));
                }
            }
        }
    }

    private static IEnumerable<(Guid LineId, Guid ProductId, int Quantity)> GetGoods(
        Shipment parcel,
        IReadOnlyList<LineItem> orderLines,
        Dictionary<Guid, List<BundlePart>> bundles)
    {
        if (ReadGoods(parcel) is { } goods)
        {
            foreach (var (key, quantity) in goods.Taken)
            {
                var (lineId, productId) = ParseKey(key);
                yield return (lineId, productId, quantity);
            }

            yield break;
        }

        var components = ReadComponents(parcel) ?? [];
        foreach (var (lineId, forLine) in components)
        {
            foreach (var (componentId, quantity) in forLine.Where(x => x.Value > 0))
            {
                yield return (lineId, componentId, quantity);
            }
        }

        foreach (var shipped in (parcel.LineItems ?? []).Where(x => x.Quantity > 0 && !components.ContainsKey(x.Id)))
        {
            if (!FulfilmentService.IsShippableLineItem(shipped))
            {
                continue;
            }

            var line = orderLines.FirstOrDefault(x => x.Id == shipped.Id) ?? shipped;
            if (GetBundle(line, bundles) is not { } bundle)
            {
                yield return (line.Id, line.ProductId ?? Guid.Empty, shipped.Quantity);
                continue;
            }

            foreach (var part in bundle)
            {
                yield return (line.Id, part.ProductId, shipped.Quantity * part.Quantity);
            }
        }
    }

    private static List<BundlePart>? GetBundle(LineItem line, Dictionary<Guid, List<BundlePart>> bundles) =>
        line.ProductId.HasValue && bundles.TryGetValue(line.ProductId.Value, out var parts) && parts.Count > 0
            ? parts
            : null;

    private static Dictionary<Guid, Dictionary<Guid, int>>? ReadComponents(Shipment parcel) =>
        ReadJson<Dictionary<Guid, Dictionary<Guid, int>>>(parcel, BundleComponentsKey);

    private static ParcelGoods? ReadGoods(Shipment parcel)
    {
        var goods = ReadJson<ParcelGoods>(parcel, GoodsKey);
        if (goods != null)
        {
            goods.Reported = new Dictionary<string, int>(goods.Reported, StringComparer.OrdinalIgnoreCase);
            goods.Matched = new Dictionary<string, int>(goods.Matched, StringComparer.OrdinalIgnoreCase);
        }

        return goods;
    }

    private static string? ReadText(Shipment parcel, string key) =>
        parcel.ExtendedData.GetValueOrDefault(key)?.UnwrapJsonElement()?.ToString();

    private static T? ReadJson<T>(Shipment parcel, string key) where T : class
    {
        if (ReadText(parcel, key) is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
