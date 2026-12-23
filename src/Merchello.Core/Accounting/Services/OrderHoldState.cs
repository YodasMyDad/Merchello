using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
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

    // Written by fulfilment status updates since before holds had an owner.
    private const string ProviderStatusDateKey = "Fulfilment:StatusUpdatedAt";

    /// <summary>
    /// Sets the status together with its hold record. Every write that can place or end a hold must go through here, so
    /// a new hold never inherits an old owner. Everything else stored next to the record is left as it is.
    /// </summary>
    public static void SetStatus(Order order, OrderStatus status, OrderHoldOwner holdOwner = OrderHoldOwner.Staff)
    {
        order.Status = status;

        // Data that is not a JSON object belongs to something else and has no room for a record. Such a hold counts as staff's.
        if (ReadProtectedData(order) is not { } data)
        {
            return;
        }

        if (status == OrderStatus.OnHold)
        {
            data[PlacedByKey] = holdOwner.ToString();
        }
        else if (!data.Remove(PlacedByKey))
        {
            return;
        }

        order.ProtectedExtendedDataJson = data.Count == 0 ? null : data.ToJsonString();
    }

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
        return !await HasOpenDisputeAsync(db, order.InvoiceId, ct);
    }

    // The caller holds the invoice row here, and a new payment waits for that row while its own is locked. Waiting for
    // the payment would deadlock on SQL Server, so read past the lock. A dispute that is still being saved counts too.
    private static Task<bool> HasOpenDisputeAsync(MerchelloDbContext db, Guid invoiceId, CancellationToken ct)
    {
        var payments = OrderRowLock.IsSqlServer(db)
            ? db.Payments.FromSql($"SELECT * FROM [merchelloPayments] WITH (NOLOCK) WHERE [InvoiceId] = {invoiceId}")
            : db.Payments.Where(p => p.InvoiceId == invoiceId);
        return payments.AnyAsync(p => p.IsDisputed, ct);
    }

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
        Enum.TryParse<OrderHoldOwner>(ReadProtectedData(order)?[PlacedByKey]?.ToString(), ignoreCase: true, out var owner)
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
