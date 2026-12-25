using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Parameters;

namespace Merchello.Core.Subscriptions.Services.Interfaces;

/// <summary>
/// Starts the subscriptions of a paid order, and keeps on the order which of them could not be started.
/// </summary>
public interface ISubscriptionSetUpService
{
    /// <summary>
    /// Starts the subscriptions of the invoice once this payment settles it. Safe to call more than once.
    /// </summary>
    Task SetUpForPaymentAsync(Payment payment, CancellationToken ct = default);

    /// <summary>
    /// Starts the subscriptions that waited for staff to release an order held for a late or second payment.
    /// </summary>
    Task SetUpForReleasedOrderAsync(Order order, CancellationToken ct = default);

    /// <summary>
    /// The subscriptions of an invoice that were paid but do not exist. Null when there is no such invoice.
    /// </summary>
    Task<SubscriptionSetUpDto?> GetOutstandingAsync(Guid invoiceId, CancellationToken ct = default);

    /// <summary>
    /// Sets up one of them on behalf of staff. Nothing is charged for the period that was paid with the order.
    /// </summary>
    Task<CrudResult<Subscription>> SetUpLineAsync(SetUpSubscriptionParameters parameters, CancellationToken ct = default);
}
