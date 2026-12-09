namespace Merchello.Core.Subscriptions.Dtos;

public class SubscriptionInvoiceDto
{
    public Guid Id { get; set; }
    public Guid InvoiceId { get; set; }
    public string? InvoiceNumber { get; set; }
    public decimal? Total { get; set; }
    public string? CurrencyCode { get; set; }
    public DateTime PeriodStart { get; set; }
    public DateTime PeriodEnd { get; set; }
    public string? ProviderInvoiceId { get; set; }
    public DateTime DateCreated { get; set; }
}
