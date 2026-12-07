namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Payment record inside a DSAR exported invoice (omits internal fraud tool responses and risk scores).
/// </summary>
public class DsarPaymentDto
{
    public Guid Id { get; set; }

    public string PaymentType { get; set; } = string.Empty;

    public decimal Amount { get; set; }

    public string CurrencyCode { get; set; } = string.Empty;

    public string? PaymentProviderAlias { get; set; }

    public string? PaymentMethod { get; set; }

    public string? TransactionId { get; set; }

    public bool PaymentSuccess { get; set; }

    public string? RefundReason { get; set; }

    public DateTime DateCreatedUtc { get; set; }
}
