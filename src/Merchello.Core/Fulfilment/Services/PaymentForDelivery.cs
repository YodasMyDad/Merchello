using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Payments.Models;

namespace Merchello.Core.Fulfilment.Services;

/// <summary>
/// Decides whether an order is settled, so that it may go to its fulfilment provider without anybody asking for it.
/// </summary>
internal static class PaymentForDelivery
{
    /// <summary>
    /// Money that staff pay back from a paid order does not stop its delivery. After a late payment they often pay back a
    /// missing item, so that order must be settled without it first. Backorder promotion has the same rule. Needs the line
    /// items: an order of which everything was taken off has nothing to send.
    /// </summary>
    public static bool IsSettled(PaymentStatusDetails? payment, Order order, decimal invoiceTotal) =>
        payment?.Status == InvoicePaymentStatus.Paid ||
        (payment is { Status: InvoicePaymentStatus.PartiallyRefunded, HasActiveDispute: false } &&
         (LatePaymentHandler.WasHeldForLatePayment(order) ? payment.NetPayment >= invoiceTotal : payment.BalanceDue <= 0m) &&
         order.LineItems?.Any(FulfilmentService.IsShippableLineItem) == true);
}
