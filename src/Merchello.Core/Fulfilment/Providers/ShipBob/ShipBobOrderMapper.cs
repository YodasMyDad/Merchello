using System.Globalization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers.ShipBob.Models;

namespace Merchello.Core.Fulfilment.Providers.ShipBob;

/// <summary>
/// Turns a ShipBob order into Merchello updates. Webhooks and polling both use it, so they always agree.
/// A ShipBob order has one or more shipments (parcels) and each parcel has its own status.
/// See https://developer.shipbob.com/2026-01/status-reference.
/// </summary>
internal static class ShipBobOrderMapper
{
    public const string ReferenceIdKey = "ShipBobReferenceId";

    /// <summary>
    /// One status for the whole order, worked out from all of its parcels.
    /// </summary>
    public static FulfilmentStatusUpdate MapStatus(ShipBobOrderResponse order, string providerReference)
    {
        var parcels = GetParcels(order);

        return new FulfilmentStatusUpdate
        {
            ProviderReference = providerReference,
            ProviderStatus = order.Status ?? "Processing",
            MappedStatus = MapOrderStatus(order, parcels),
            StatusDate = DateTime.UtcNow,
            ErrorMessage = DescribeProblems(parcels),
            OrderId = GetOrderId(order),
            ExtendedData = string.IsNullOrWhiteSpace(order.ReferenceId)
                ? []
                : new Dictionary<string, object> { [ReferenceIdKey] = order.ReferenceId }
        };
    }

    /// <summary>
    /// One update for each parcel that has left ShipBob and for each parcel that was cancelled.
    /// </summary>
    public static IReadOnlyList<FulfilmentShipmentUpdate> MapShipments(ShipBobOrderResponse order, string providerReference)
    {
        var parcels = GetParcels(order);
        List<FulfilmentShipmentUpdate> updates = [];

        foreach (var (parcel, status) in parcels)
        {
            var update = new FulfilmentShipmentUpdate
            {
                ProviderReference = providerReference,
                ProviderShipmentId = parcel.Id.ToString(CultureInfo.InvariantCulture),
                OrderId = GetOrderId(order)
            };

            if (status == OrderStatus.Cancelled)
            {
                updates.Add(update with { IsCancelled = true });
                continue;
            }

            if (!HasLeft(status))
            {
                continue;
            }

            var items = GetShippedItems(order, parcel, parcels);
            if (items.Count == 0 && parcels.Count > 1)
            {
                // An update without items stands for everything on the order, which is wrong for one of several parcels.
                // The order status still tells Merchello that something was sent.
                continue;
            }

            updates.Add(update with
            {
                TrackingNumber = parcel.Tracking?.TrackingNumber,
                TrackingUrl = parcel.Tracking?.TrackingUrl,
                Carrier = parcel.Tracking?.Carrier,
                ShippedDate = ToUtc(parcel.Tracking?.ShippingDate ?? parcel.ActualFulfillmentDate ?? parcel.LastUpdatedAt)
                              ?? DateTime.UtcNow,
                IsDelivered = status == OrderStatus.Completed,
                Items = items.Count > 0 ? items : null
            });
        }

        return updates;
    }

    /// <summary>
    /// The parcels as one update, so that they are applied together and their order in the list makes no difference.
    /// </summary>
    public static IReadOnlyList<FulfilmentShipmentUpdate> MapShipmentsTogether(ShipBobOrderResponse order, string providerReference)
    {
        var updates = MapShipments(order, providerReference);
        return updates.Count < 2 ? updates : [updates[0] with { OtherShipments = updates.Skip(1).ToList() }];
    }

    private static Guid? GetOrderId(ShipBobOrderResponse order) =>
        Guid.TryParse(order.ReferenceId, out var orderId) ? orderId : null;

    private static List<(ShipBobShipment Parcel, OrderStatus Status)> GetParcels(ShipBobOrderResponse order) =>
        (order.Shipments ?? [])
            .Select(parcel => (parcel, ShipBobStatusMapper.MapShipmentStatus(parcel.Status, parcel.StatusDetails?.FirstOrDefault()?.Id)))
            .ToList();

    private static bool HasLeft(OrderStatus parcelStatus) => parcelStatus is OrderStatus.Shipped or OrderStatus.Completed;

    private static OrderStatus MapOrderStatus(
        ShipBobOrderResponse order,
        IReadOnlyList<(ShipBobShipment Parcel, OrderStatus Status)> parcels)
    {
        if (parcels.Count == 0)
        {
            return ShipBobStatusMapper.MapOrderStatus(order.Status);
        }

        var active = parcels.Where(x => x.Status != OrderStatus.Cancelled).ToList();
        if (active.Count == 0)
        {
            return OrderStatus.Cancelled;
        }

        if (active.Any(x => HasLeft(x.Status)))
        {
            // A parcel that is still held cannot take back what has already been sent: the order is partly shipped.
            if (active.Any(x => !HasLeft(x.Status)) || (active.Count < parcels.Count && IsShortAfterCancelledParcel(order, active)))
            {
                return OrderStatus.PartiallyShipped;
            }

            return active.All(x => x.Status == OrderStatus.Completed) ? OrderStatus.Completed : OrderStatus.Shipped;
        }

        return active.Any(x => x.Status == OrderStatus.OnHold) ? OrderStatus.OnHold : OrderStatus.Processing;
    }

    /// <summary>
    /// Whether a cancelled parcel left goods unsent. It did not when another parcel replaced it.
    /// </summary>
    private static bool IsShortAfterCancelledParcel(
        ShipBobOrderResponse order,
        IReadOnlyList<(ShipBobShipment Parcel, OrderStatus Status)> active)
    {
        var ordered = GetOrderedQuantities(order);
        var shipped = active
            .SelectMany(x => GetShippedItems(order, x.Parcel, active))
            .GroupBy(item => item.Sku, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(item => item.QuantityShipped), StringComparer.OrdinalIgnoreCase);

        return ordered.Count == 0 || shipped.Count == 0
            ? ShipBobStatusMapper.MapOrderStatus(order.Status) == OrderStatus.PartiallyShipped
            : ordered.Any(line => shipped.GetValueOrDefault(line.Key) < line.Value);
    }

    private static Dictionary<string, int> GetOrderedQuantities(ShipBobOrderResponse order) =>
        (order.Products ?? [])
            .Select(product => (Sku: FirstText(product.Sku, product.ReferenceId), product.Quantity))
            .Where(product => product.Sku != null && product.Quantity > 0)
            .GroupBy(product => product.Sku!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(product => product.Quantity), StringComparer.OrdinalIgnoreCase);

    private static List<FulfilmentShippedItem> GetShippedItems(
        ShipBobOrderResponse order,
        ShipBobShipment parcel,
        IReadOnlyList<(ShipBobShipment Parcel, OrderStatus Status)> parcels)
    {
        var ordered = GetOrderedQuantities(order);
        var activeProducts = parcels
            .Where(x => x.Status != OrderStatus.Cancelled)
            .SelectMany(x => x.Parcel.Products ?? [])
            .ToList();

        return (parcel.Products ?? [])
            .Select(product => (Sku: GetSku(order, product), Product: product))
            .Where(x => x.Sku != null)
            .GroupBy(x => x.Sku!, StringComparer.OrdinalIgnoreCase)
            .Select(group => new FulfilmentShippedItem
            {
                Sku = group.Key,
                QuantityShipped = GetShippedQuantity(
                    group.Select(x => x.Product).ToList(),
                    activeProducts.Where(p => string.Equals(GetSku(order, p), group.Key, StringComparison.OrdinalIgnoreCase)).ToList(),
                    ordered.TryGetValue(group.Key, out var quantity) ? quantity : null)
            })
            .Where(item => item.QuantityShipped > 0)
            .ToList();
    }

    /// <summary>
    /// ShipBob gives the quantity of each inventory item in a parcel, not of the product. One product can be several
    /// inventory items, or a pack of the same one, so the count is converted with the quantity that was ordered.
    /// </summary>
    private static int GetShippedQuantity(
        IReadOnlyList<ShipBobShipmentProduct> inParcel,
        IReadOnlyList<ShipBobShipmentProduct> inAllParcels,
        int? ordered)
    {
        var direct = inParcel.Sum(product => product.Quantity);
        if (direct > 0)
        {
            return direct;
        }

        var parcelUnits = SumByInventoryItem(inParcel);
        if (parcelUnits.Count == 0)
        {
            // Listed without quantities: only certain when no other parcel holds the same product.
            return inAllParcels.Count == inParcel.Count ? ordered ?? 0 : 0;
        }

        var allUnits = SumByInventoryItem(inAllParcels);
        var shipped = parcelUnits.Min(item =>
        {
            var total = allUnits.GetValueOrDefault(item.Key);
            var unitsPerProduct = ordered is > 0 && total > ordered && total % ordered.Value == 0 ? total / ordered.Value : 1;
            return item.Value / unitsPerProduct;
        });

        return ordered.HasValue ? Math.Min(shipped, ordered.Value) : shipped;
    }

    private static Dictionary<int, int> SumByInventoryItem(IEnumerable<ShipBobShipmentProduct> products) =>
        products
            .SelectMany(product => product.InventoryItems ?? [])
            .Where(item => item.Quantity > 0)
            .GroupBy(item => item.Id)
            .ToDictionary(g => g.Key, g => g.Sum(item => item.Quantity));

    private static string? GetSku(ShipBobOrderResponse order, ShipBobShipmentProduct product) =>
        FirstText(
            product.Sku,
            product.Id.HasValue ? order.Products?.FirstOrDefault(p => p.Id == product.Id)?.Sku : null,
            product.ReferenceId);

    private static string? FirstText(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    /// <summary>
    /// What staff need to look at, parcel by parcel, or null when nothing is wrong.
    /// </summary>
    private static string? DescribeProblems(IReadOnlyList<(ShipBobShipment Parcel, OrderStatus Status)> parcels)
    {
        var problems = parcels
            .Select(x =>
            {
                var detail = x.Parcel.StatusDetails?.FirstOrDefault();
                var isDeliveryProblem = ShipBobStatusMapper.IsDeliveryException(x.Parcel.Status, detail?.Id);
                var problem = x.Status switch
                {
                    OrderStatus.Cancelled => "was cancelled",
                    OrderStatus.OnHold => "is on hold",
                    _ when isDeliveryProblem => "has a delivery problem",
                    _ => null
                };
                if (problem == null)
                {
                    return null;
                }

                var reason = x.Status == OrderStatus.Cancelled || isDeliveryProblem
                    ? null
                    : FirstText(detail?.Description, detail?.Name);
                return $"ShipBob parcel {x.Parcel.Id} {problem}{(reason == null ? "" : $" ({reason})")}.";
            })
            .Where(text => text != null)
            .ToList();

        return problems.Count == 0 ? null : string.Join(" ", problems);
    }

    private static DateTime? ToUtc(DateTime? value) => value?.Kind switch
    {
        null => null,
        DateTimeKind.Unspecified => DateTime.SpecifyKind(value.Value, DateTimeKind.Utc),
        _ => value.Value.ToUniversalTime()
    };
}
