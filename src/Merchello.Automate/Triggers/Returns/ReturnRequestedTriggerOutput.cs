using Merchello.Automate.Triggers.Base;

namespace Merchello.Automate.Triggers.Returns;

public sealed class ReturnRequestedTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid ReturnId { get; init; }
    public string RmaNumber { get; init; } = string.Empty;
    public Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public Guid CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
    public string ReturnType { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public decimal RefundAmount { get; init; }
    public string CurrencyCode { get; init; } = "USD";
    public int ItemCount { get; init; }
    public DateTime DateRequestedUtc { get; init; }
}
