namespace Merchello.Core.Accounting.Models;

/// <summary>
/// Well-known transactional order email types supported by backoffice Resend Email.
/// </summary>
public enum OrderEmailType
{
    /// <summary>
    /// Order confirmation email (invoice.created / order.created).
    /// </summary>
    OrderConfirmation = 0,

    /// <summary>
    /// Invoice / payment receipt email (invoice.paid / payment.created, falling back to invoice.created when unpaid).
    /// </summary>
    Invoice = 1,

    /// <summary>
    /// Shipping confirmation email (shipment.shipped, falling back to shipment.created when preparing).
    /// </summary>
    ShippingConfirmation = 2
}
