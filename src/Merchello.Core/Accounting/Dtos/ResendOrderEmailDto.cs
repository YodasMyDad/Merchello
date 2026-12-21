namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Request DTO for resending a transactional email for an order/invoice.
/// </summary>
public class ResendOrderEmailDto
{
    /// <summary>
    /// Target email type: "orderConfirmation", "invoice", or "shippingConfirmation".
    /// </summary>
    public string EmailType { get; set; } = "orderConfirmation";

    /// <summary>
    /// Optional shipment ID when resending a shipping confirmation email.
    /// Defaults to the latest non-cancelled shipment on the invoice.
    /// </summary>
    public Guid? ShipmentId { get; set; }

    /// <summary>
    /// Optional override recipient email address (defaults to the email configuration's recipient expression).
    /// </summary>
    public string? RecipientEmail { get; set; }
}
