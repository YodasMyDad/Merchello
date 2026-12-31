using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Handlers.Interfaces;

/// <summary>
/// Handler for order status transitions. Implement this interface to customize status validation and behavior.
/// </summary>
/// <remarks>
/// The methods can run inside the database transaction of the change. If the database is busy, Merchello rolls the transaction
/// back and runs it again, so a method can be called twice for one change, and the first call can be about a change that was
/// not saved. Only change the order here. Send emails and call other systems from a notification handler for
/// <see cref="Merchello.Core.Notifications.Order.OrderStatusChangedNotification"/>, which runs after the change is saved.
/// </remarks>
public interface IOrderStatusHandler
{
    /// <summary>
    /// Determines if a status transition is allowed
    /// </summary>
    Task<bool> CanTransitionAsync(Order order, OrderStatus newStatus, CancellationToken cancellationToken = default);

    /// <summary>
    /// Called before a status change is applied (allows validation or side effects)
    /// </summary>
    Task OnStatusChangingAsync(Order order, OrderStatus oldStatus, OrderStatus newStatus, CancellationToken cancellationToken = default);

    /// <summary>
    /// Called after a status change has been successfully applied
    /// </summary>
    Task OnStatusChangedAsync(Order order, OrderStatus oldStatus, OrderStatus newStatus, CancellationToken cancellationToken = default);
}

