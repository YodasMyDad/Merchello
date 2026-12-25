using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;

namespace Merchello.Core.Accounting.Extensions;

/// <summary>
/// Extension methods for orders that are on hold.
/// </summary>
public static class OrderHoldExtensions
{
    /// <summary>
    /// Whether the order is on hold only until the post-purchase window ends or its fulfilment provider clears it.
    /// Setting <see cref="OrderStatus.OnHold"/> again turns it into a lasting hold. Needs <see cref="Order.Invoice"/> loaded.
    /// </summary>
    public static bool IsOnTemporaryHold(this Order order) => OrderHoldState.IsTemporaryHold(order);

    /// <summary>
    /// Whether staff can put the order on hold: it can still be stopped, and no lasting hold is on it yet. Needs
    /// <see cref="Order.Invoice"/> loaded.
    /// </summary>
    public static bool CanBePutOnHold(this Order order) =>
        order.Invoice is not { IsCancelled: true } and not { IsDeleted: true } &&
        (order.Status is OrderStatus.Pending or OrderStatus.AwaitingStock or OrderStatus.ReadyToFulfill or
             OrderStatus.Processing or OrderStatus.PartiallyShipped or OrderStatus.FulfilmentFailed ||
         order.IsOnTemporaryHold());

    /// <summary>
    /// Whether the order is still on hold although its custom status stands for another order status. After an assignment
    /// that asked to change the order status too, this means that only the label changed. Needs
    /// <see cref="Order.CustomOrderStatus"/> loaded.
    /// </summary>
    public static bool IsHeldDespiteCustomStatus(this Order order) =>
        order.Status == OrderStatus.OnHold &&
        order.CustomOrderStatus?.MappedOrderStatus is not (null or OrderStatus.OnHold);
}
