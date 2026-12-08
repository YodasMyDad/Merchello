namespace Merchello.Automate.Actions.Orders;

public sealed class GetInvoiceActionOutput
{
    public bool Found { get; init; }
    public Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
    public string SourceType { get; init; } = string.Empty;
    public string Channel { get; init; } = string.Empty;
    public string? PurchaseOrder { get; init; }
    public bool IsCancelled { get; init; }
    public DateTime? DueDateUtc { get; init; }
    public decimal SubTotal { get; init; }
    public decimal Discount { get; init; }
    public decimal Tax { get; init; }
    public decimal Total { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public decimal TotalInStoreCurrency { get; init; }
    public string StoreCurrencyCode { get; init; } = string.Empty;
    public decimal? PricingExchangeRate { get; init; }
    public string PaymentStatus { get; init; } = string.Empty;
    public decimal TotalPaid { get; init; }
    public decimal TotalRefunded { get; init; }
    public decimal BalanceDue { get; init; }
    public decimal? BalanceDueInStoreCurrency { get; init; }
    public bool HasActiveDispute { get; init; }
    public decimal? MaxRiskScore { get; init; }
    public string? RiskLevel { get; init; }
    public int OrderCount { get; init; }
    public IReadOnlyList<AutomateInvoiceOrderSummary> Orders { get; init; } = [];
    public DateTime DateCreatedUtc { get; init; }
}
