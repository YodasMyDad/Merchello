using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Customers.Services.Interfaces;

/// <summary>
/// Decides which orders a customer account may see. An order that was matched to the account by email address only
/// stays hidden until the account holder proves that the address on the order is theirs.
/// </summary>
public interface ICustomerOrderVisibilityService
{
    /// <summary>
    /// The invoices of this customer that the account must not show, or an empty set.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetHiddenInvoiceIdsAsync(Guid customerId, CancellationToken ct = default);

    /// <summary>
    /// The subscriptions of this customer that started with, or renewed as, an invoice that the account must not show.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetHiddenSubscriptionIdsAsync(Guid customerId, CancellationToken ct = default);

    /// <summary>
    /// Whether the account of the invoice's customer must not show or use this invoice.
    /// </summary>
    Task<bool> IsHiddenAsync(Invoice invoice, CancellationToken ct = default);

    /// <summary>
    /// Whether the holder of the customer's account used a link that was sent to the customer's address.
    /// </summary>
    Task<bool> IsEmailConfirmedAsync(Guid customerId, CancellationToken ct = default);
}
