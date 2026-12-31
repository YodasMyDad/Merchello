using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.Invoice;

/// <summary>
/// Published when a change to an order lowers its total to what was already paid, so the invoice is now fully paid
/// although no payment came in. What starts when an order is paid also has to start here, but only what has not started
/// yet. An order can be on hold, so check that the same way as for a payment.
/// </summary>
public class InvoicePaidByEditNotification(
    Accounting.Models.Invoice invoice,
    Accounting.Models.Payment? payment) : MerchelloNotification
{
    /// <summary>
    /// Gets the invoice, as saved.
    /// </summary>
    public Accounting.Models.Invoice Invoice { get; } = invoice;

    /// <summary>
    /// Gets the newest payment that counts, or null when the total is now zero and nothing was ever paid.
    /// </summary>
    public Accounting.Models.Payment? Payment { get; } = payment;

    /// <summary>
    /// Whether the invoice was fully paid before, was then raised, and is now lowered again. Those who were told that it is
    /// paid must not be told again.
    /// </summary>
    public bool WasPaidBefore { get; init; }
}
