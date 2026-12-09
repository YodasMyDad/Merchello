namespace Merchello.Core.Customers.Dtos;

public class CustomerGiftCardSummaryDto
{
    public Guid Id { get; set; }
    public string MaskedCode { get; set; } = string.Empty;
    public decimal InitialBalance { get; set; }
    public decimal CurrentBalance { get; set; }
    public string CurrencyCode { get; set; } = "USD";
    public string FormattedBalance { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTime? ExpirationDate { get; set; }
}
