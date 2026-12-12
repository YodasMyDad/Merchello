namespace Merchello.Core.DraftOrders.Models;

/// <summary>
/// Payment state of the checkout invoice a draft order was converted into, as it affects the draft's payment link.
/// </summary>
public enum DraftOrderCheckoutPaymentState
{
    /// <summary>
    /// No converted invoice, or one with no payment taken and no payment in progress: the payment link can be used.
    /// </summary>
    None = 0,

    /// <summary>
    /// An asynchronous or redirect payment was started within the pending-payment window and has not settled yet.
    /// </summary>
    PaymentInProgress = 10,

    /// <summary>
    /// Payment has been captured or authorized against the converted invoice.
    /// </summary>
    Paid = 20
}
