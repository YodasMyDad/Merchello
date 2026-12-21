namespace Merchello.Core.Returns.Dtos;

public class ReturnRefundablePaymentDto
{
    public Guid PaymentId { get; set; }
    public string? ProviderAlias { get; set; }
    public string? PaymentMethod { get; set; }
    public string? TransactionId { get; set; }
    public decimal OriginalAmount { get; set; }
    public decimal RefundableAmount { get; set; }
    public string FormattedRefundableAmount { get; set; } = string.Empty;
    public string CurrencyCode { get; set; } = "USD";
    public bool SupportsAutomaticRefund { get; set; }
    public bool SupportsPartialRefunds { get; set; }
    public DateTime DateCreated { get; set; }
}
