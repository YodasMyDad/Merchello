using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Summary of an abandoned checkout associated with a customer for the Customer Detail workspace.
/// </summary>
public class CustomerAbandonedCheckoutSummaryDto
{
    public Guid Id { get; set; }
    public AbandonedCheckoutStatus Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public string StatusCssClass { get; set; } = string.Empty;
    public decimal BasketTotal { get; set; }
    public string? CurrencyCode { get; set; }
    public string? CurrencySymbol { get; set; }
    public int ItemCount { get; set; }
    public int RecoveryEmailsSent { get; set; }
    public DateTime? LastRecoveryEmailSentUtc { get; set; }
    public DateTime? DateAbandoned { get; set; }
    public DateTime? DateRecovered { get; set; }
    public DateTime? DateConverted { get; set; }
    public DateTime LastActivityUtc { get; set; }
    public Guid? RecoveredInvoiceId { get; set; }
    public bool IsUnsubscribed { get; set; }
}
