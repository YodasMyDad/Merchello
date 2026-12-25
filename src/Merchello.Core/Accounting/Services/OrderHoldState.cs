using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.DigitalProducts.Services;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Upsells.Services;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// The record of who placed an order's current hold. It is written with the status itself, so the two cannot disagree.
/// A hold without a record belongs to staff, apart from one a post-purchase window placed before the record existed.
/// </summary>
internal static class OrderHoldState
{
    /// <summary>
    /// Key in <see cref="Order.ProtectedExtendedDataJson"/>. Staff see it on the order, storefront callers never do.
    /// </summary>
    public const string PlacedByKey = "HoldPlacedBy";

    // Together with the owner these describe one hold, and go away with it.
    private const string PlacedAtKey = "HoldPlacedAtUtc";
    private const string PreviousStatusKey = "HoldPreviousStatus";
    private const string ReasonKey = "HoldReason";
    private const string StaffNameKey = "HoldStaffName";

    // Since when the hold blocks downloads. A new hold on a held order does not change it.
    private const string DownloadsBlockedSinceKey = "HoldDownloadsBlockedSinceUtc";

    private static readonly string[] RecordKeys =
        [PlacedByKey, PlacedAtKey, PreviousStatusKey, ReasonKey, StaffNameKey, DownloadsBlockedSinceKey];

    // Written by fulfilment status updates since before holds had an owner.
    private const string ProviderStatusDateKey = "Fulfilment:StatusUpdatedAt";

    /// <summary>
    /// <see cref="SetStatus"/> for a change that can let a held order continue: download links get back the time during
    /// which the hold blocked them. Call it in the write scope that changes the status.
    /// </summary>
    public static async Task SetStatusAsync(
        MerchelloDbContext db,
        Order order,
        OrderStatus status,
        OrderHoldOwner holdOwner = OrderHoldOwner.Staff,
        OrderHoldDetails? details = null,
        CancellationToken ct = default)
    {
        var blockedSinceUtc = order.Status == OrderStatus.OnHold && status is not (OrderStatus.OnHold or OrderStatus.Cancelled)
            ? ReadDateUtc(order, DownloadsBlockedSinceKey)
            : null;

        SetStatus(order, status, holdOwner, details);

        if (blockedSinceUtc is { } since)
        {
            await HeldDownloadTime.GiveBackAsync(db, order.Id, since, ct);
        }
    }

    /// <summary>
    /// Sets the status together with its hold record. Every write that can place or end a hold must go through here, so
    /// a new hold never inherits an old owner. Everything else stored next to the record is left as it is.
    /// </summary>
    /// <param name="order">The order to change.</param>
    /// <param name="status">The new status.</param>
    /// <param name="holdOwner">Who owns the hold, when the status is <see cref="OrderStatus.OnHold"/>.</param>
    /// <param name="details">
    /// Given when somebody asks for a hold, also on an order that is already held: it then counts as a new hold. Without
    /// it, an owner that reports its own hold again changes nothing.
    /// </param>
    public static void SetStatus(
        Order order,
        OrderStatus status,
        OrderHoldOwner holdOwner = OrderHoldOwner.Staff,
        OrderHoldDetails? details = null)
    {
        var previousStatus = order.Status;
        order.Status = status;

        // Data that is not a JSON object belongs to something else and has no room for a record. Such a hold counts as staff's.
        if (ReadProtectedData(order) is not { } data)
        {
            return;
        }

        if (status == OrderStatus.OnHold)
        {
            var wasOnHold = previousStatus == OrderStatus.OnHold;
            if (wasOnHold && details == null && ReadRecord(order) == holdOwner)
            {
                return;
            }

            data[PlacedByKey] = holdOwner.ToString();
            var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            data[PlacedAtKey] = now;
            if (holdOwner != OrderHoldOwner.PostPurchase && (!wasOnHold || !data.ContainsKey(DownloadsBlockedSinceKey)))
            {
                data[DownloadsBlockedSinceKey] = now;
            }

            SetOrRemove(data, ReasonKey, details?.Reason);
            SetOrRemove(data, StaffNameKey, details?.StaffName);
            if (!wasOnHold)
            {
                data[PreviousStatusKey] = previousStatus.ToString();
            }
        }
        else if (RecordKeys.Count(data.Remove) == 0)
        {
            return;
        }

        order.ProtectedExtendedDataJson = data.Count == 0 ? null : data.ToJsonString();
    }

    /// <summary>
    /// Identifies the hold an order is on. Empty for a hold from before the record existed.
    /// </summary>
    public static string GetVersion(Order order) => ReadValue(order, PlacedAtKey) ?? string.Empty;

    /// <summary>
    /// When the hold was placed (UTC), when it is known.
    /// </summary>
    public static DateTime? GetPlacedAtUtc(Order order) => ReadDateUtc(order, PlacedAtKey);

    private static DateTime? ReadDateUtc(Order order, string key) =>
        DateTime.TryParse(
            ReadValue(order, key),
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var dateUtc)
            ? dateUtc
            : null;

    /// <summary>
    /// The reason given for the hold and who placed it by hand, when they are known.
    /// </summary>
    public static OrderHoldDetails GetDetails(Order order) => new(ReadValue(order, ReasonKey), ReadValue(order, StaffNameKey));

    /// <summary>
    /// Whether the order still waited for stock when it was held, or holds no stock because a late payment reopened it.
    /// Needs the line items, and <see cref="Order.Invoice"/> for a hold from before the record existed.
    /// </summary>
    public static bool IsWaitingForStock(Order order)
    {
        if (UnreservedStock.Has(order))
        {
            return true;
        }

        // These lines may have got their stock in the meantime. Backorder promotion checks that right after the release,
        // so waiting is the safe answer.
        return GetPreviousStatus(order) is { } previousStatus and not OrderStatus.Cancelled
            ? previousStatus == OrderStatus.AwaitingStock
            : order.LineItems?.Any(li => li.GetIsBackorder()) == true;
    }

    /// <summary>
    /// The status an order on hold returns to. It follows from what happened to the order, also during the hold, because
    /// shipments and provider updates are still recorded then. Needs the line items, shipments and
    /// <see cref="Order.Invoice"/> loaded.
    /// </summary>
    public static OrderStatus GetReleaseStatus(Order order)
    {
        var previousStatus = GetPreviousStatus(order);
        var shipments = (order.Shipments ?? []).Where(s => s.Status != ShipmentStatus.Cancelled).ToList();
        var ordered = (order.LineItems ?? []).Where(IsShippable).Sum(li => li.Quantity);
        var shipped = shipments
            .Where(s => s.Status is ShipmentStatus.Shipped or ShipmentStatus.Delivered or ShipmentStatus.PickedUp)
            .SelectMany(s => s.LineItems ?? [])
            .Where(IsShippable)
            .Sum(li => li.Quantity);

        // A provider can report "shipped" without a shipment. Then the date and the earlier status are all there is.
        var hasNoShipments = (order.Shipments ?? []).Count == 0;
        if ((ordered > 0 && shipped >= ordered) ||
            (hasNoShipments && (order.ShippedDate != null || previousStatus == OrderStatus.Shipped)))
        {
            return shipments.Count > 0 &&
                   shipments.All(s => s.Status is ShipmentStatus.Delivered or ShipmentStatus.PickedUp)
                ? OrderStatus.Completed
                : OrderStatus.Shipped;
        }

        if (shipped > 0 || (hasNoShipments && previousStatus == OrderStatus.PartiallyShipped))
        {
            return OrderStatus.PartiallyShipped;
        }

        // The provider already has the order, or somebody is packing it. ReadyToFulfill would send it a second time.
        if (!string.IsNullOrWhiteSpace(order.FulfilmentProviderReference) ||
            shipments.Count > 0 ||
            (previousStatus == OrderStatus.Processing && string.IsNullOrWhiteSpace(order.FulfilmentErrorMessage)))
        {
            return OrderStatus.Processing;
        }

        return IsWaitingForStock(order) ? OrderStatus.AwaitingStock : OrderStatus.ReadyToFulfill;
    }

    // Before the record existed, only a post-purchase window kept the status an order had before its hold.
    private static OrderStatus? GetPreviousStatus(Order order)
    {
        if (Enum.TryParse<OrderStatus>(ReadValue(order, PreviousStatusKey), out var recorded))
        {
            return recorded;
        }

        return order.Invoice != null &&
               PostPurchaseInvoiceState.ReadHeldOrders(order.Invoice.ExtendedData).TryGetValue(order.Id, out var beforeWindow)
            ? beforeWindow
            : null;
    }

    private static bool IsShippable(LineItem lineItem) =>
        lineItem.LineItemType is LineItemType.Product or LineItemType.Custom &&
        !(lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsDigital, out var isDigital) &&
          isDigital.UnwrapJsonElement() is true or "true" or "True");

    private static void SetOrRemove(JsonObject data, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            data.Remove(key);
        }
        else
        {
            data[key] = value;
        }
    }

    private static string? ReadValue(Order order, string key) => ReadProtectedData(order)?[key]?.ToString();

    /// <summary>
    /// Whether <paramref name="releasedBy"/> may end the hold the order is on. A provider that reports progress may also
    /// end a post-purchase hold, because the parcel is already moving. Needs <see cref="Order.Invoice"/> loaded. Call it
    /// in the write scope that changes the status, after <see cref="OrderRowLock"/>.
    /// </summary>
    public static async Task<bool> CanReleaseAsync(
        MerchelloDbContext db,
        Order order,
        OrderHoldOwner releasedBy,
        CancellationToken ct)
    {
        if (order.Status != OrderStatus.OnHold)
        {
            return false;
        }

        if (releasedBy == OrderHoldOwner.Staff)
        {
            return true;
        }

        var owner = await GetOwnerAsync(db, order, ct);
        if (owner == OrderHoldOwner.Staff ||
            (owner != releasedBy && releasedBy != OrderHoldOwner.FulfilmentProvider))
        {
            return false;
        }

        // The dispute handler takes the hold over. This covers the moment before it runs, or a failure in it.
        return !await GetPaymentsPastLocks(db, order.InvoiceId).AnyAsync(p => p.IsDisputed, ct);
    }

    // The caller holds the invoice row here, and a new payment waits for that row while its own is locked. Waiting for
    // the payment would deadlock on SQL Server, so read past the lock. A dispute that is still being saved counts too.
    internal static IQueryable<Payment> GetPaymentsPastLocks(MerchelloDbContext db, Guid invoiceId) =>
        OrderRowLock.IsSqlServer(db)
            ? db.Payments.FromSql($"SELECT * FROM [merchelloPayments] WITH (NOLOCK) WHERE [InvoiceId] = {invoiceId}")
            : db.Payments.Where(p => p.InvoiceId == invoiceId);

    /// <summary>
    /// Who owns the hold of an order that is <see cref="OrderStatus.OnHold"/>. Needs <see cref="Order.Invoice"/> loaded.
    /// </summary>
    public static async Task<OrderHoldOwner> GetOwnerAsync(MerchelloDbContext db, Order order, CancellationToken ct)
    {
        if (ReadRecord(order) is { } recorded)
        {
            return recorded;
        }

        // Before the upgrade, staff placed a hold on a held order by assigning a custom status that maps to it.
        return IsUnrecordedPostPurchaseHold(order) &&
               !(order.CustomOrderStatusId is { } customStatusId &&
                 await db.CustomOrderStatuses.AnyAsync(
                     s => s.Id == customStatusId && s.MappedOrderStatus == OrderStatus.OnHold, ct))
            ? OrderHoldOwner.PostPurchase
            : OrderHoldOwner.Staff;
    }

    /// <summary>
    /// Whether the order is on hold and something other than staff is expected to end it.
    /// Needs <see cref="Order.Invoice"/> loaded.
    /// </summary>
    public static bool IsTemporaryHold(Order order) =>
        order.Status == OrderStatus.OnHold &&
        (ReadRecord(order) is { } recorded
            ? recorded != OrderHoldOwner.Staff
            : IsUnrecordedPostPurchaseHold(order));

    private static OrderHoldOwner? ReadRecord(Order order) =>
        Enum.TryParse<OrderHoldOwner>(ReadValue(order, PlacedByKey), ignoreCase: true, out var owner)
            ? owner
            : null;

    /// <summary>
    /// The order's protected data as a JSON object, empty when there is none. Null when it is not an object.
    /// </summary>
    private static JsonObject? ReadProtectedData(Order order)
    {
        if (string.IsNullOrWhiteSpace(order.ProtectedExtendedDataJson))
        {
            return [];
        }

        try
        {
            var data = JsonNode.Parse(order.ProtectedExtendedDataJson) as JsonObject;
            _ = data?.Count; // Duplicate names are only rejected on first use.
            return data;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }
    }

    // An order still on hold after a provider update had its hold confirmed by the provider: older versions let every
    // other update end it.
    private static bool IsUnrecordedPostPurchaseHold(Order order) =>
        order.Invoice != null &&
        ReadProtectedData(order) != null &&
        PostPurchaseInvoiceState.ReadHeldOrders(order.Invoice.ExtendedData).ContainsKey(order.Id) &&
        !order.ExtendedData.ContainsKey(ProviderStatusDateKey);
}
