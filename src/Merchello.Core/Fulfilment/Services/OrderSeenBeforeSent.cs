using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Fulfilment.Services;

/// <summary>
/// A mark on orders that this version knew before they were sent. An order that is already sent and has no mark was sent
/// by an earlier version, so recording its parcels now must not start emails to the customer.
/// </summary>
internal static class OrderSeenBeforeSent
{
    public const string Key = "Fulfilment:SeenBeforeSent";

    public static bool IsMarked(Order order) => order.ExtendedData.ContainsKey(Key);

    /// <summary>
    /// Whether an order with this status has been sent. One that waits again with a shipped date was sent before a hold.
    /// </summary>
    public static bool IsSent(OrderStatus status, DateTime? shippedDate) =>
        status is OrderStatus.Shipped or OrderStatus.Completed ||
        (status is OrderStatus.OnHold or OrderStatus.ReadyToFulfill or OrderStatus.Processing && shippedDate.HasValue);

    /// <summary>
    /// Marks the order unless it had already been sent. Give the status and date it had before the current change.
    /// </summary>
    public static void Mark(Order order, OrderStatus statusBefore, DateTime? shippedDateBefore)
    {
        if (!IsMarked(order) && !IsSent(statusBefore, shippedDateBefore))
        {
            order.ExtendedData[Key] = true;
        }
    }
}
