using Merchello.Automate.Triggers.Base;
namespace Merchello.Automate.Triggers.Orders;

public sealed class InvoiceDueSoonTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public int DaysUntilDue { get; init; }
    public DateTime? DueDateUtc { get; init; }
    public decimal BalanceDue { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public decimal BalanceDueInStoreCurrency { get; init; }
    public string StoreCurrencyCode { get; init; } = string.Empty;
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
}
