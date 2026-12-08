using Merchello.Automate.Triggers.Base;
namespace Merchello.Automate.Triggers.Orders;

public sealed class DraftOrderConvertedTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid DraftOrderId { get; init; }
    public string DraftNumber { get; init; } = string.Empty;
    public Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
    public decimal Total { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public DateTime DateUpdatedUtc { get; init; }
}
