namespace Merchello.Core.Customers.Dtos;

public class CustomerOrderListItemDto
{
    public Guid Id { get; set; }
    public string InvoiceNumber { get; set; } = string.Empty;
    public DateTime DateCreated { get; set; }
    public decimal Total { get; set; }
    public string FormattedTotal { get; set; } = string.Empty;
    public string CurrencyCode { get; set; } = string.Empty;
    public string CurrencySymbol { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfillmentStatus { get; set; } = string.Empty;
    public bool IsCancelled { get; set; }
    public int ItemCount { get; set; }
}
