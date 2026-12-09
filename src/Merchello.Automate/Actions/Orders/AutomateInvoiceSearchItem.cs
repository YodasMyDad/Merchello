namespace Merchello.Automate.Actions.Orders;

public sealed class AutomateInvoiceSearchItem
{
    public Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
    public string SourceType { get; init; } = string.Empty;
    public string? Channel { get; init; }
    public decimal Total { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public decimal TotalInStoreCurrency { get; init; }
    public string StoreCurrencyCode { get; init; } = string.Empty;
    public bool IsCancelled { get; init; }
    public DateTime? DueDateUtc { get; init; }
    public DateTime DateCreatedUtc { get; init; }
    public int OrderCount { get; init; }
}
