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
}
