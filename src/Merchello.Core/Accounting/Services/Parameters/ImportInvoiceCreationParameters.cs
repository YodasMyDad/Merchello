using Merchello.Core.Accounting.Models;
using Merchello.Core.Locality.Models;

namespace Merchello.Core.Accounting.Services.Parameters;

public class ImportInvoiceCreationParameters
{
    public required string InvoiceNumber { get; set; }
    public required Guid CustomerId { get; set; }
    public Guid? StoreId { get; set; }
    public required Address BillingAddress { get; set; }
    public required Address ShippingAddress { get; set; }
    public required string CurrencyCode { get; set; }
    public required string StoreCurrencyCode { get; set; }
    public decimal? PricingExchangeRate { get; set; }
    public string? PricingExchangeRateSource { get; set; }
    public DateTime? PricingExchangeRateTimestampUtc { get; set; }
    public string Channel { get; set; } = "Online Store";
    public decimal SubTotal { get; set; }
    public decimal Discount { get; set; }
    public decimal AdjustedSubTotal { get; set; }
    public decimal Tax { get; set; }
    public decimal Total { get; set; }
    public decimal? SubTotalInStoreCurrency { get; set; }
    public decimal? DiscountInStoreCurrency { get; set; }
    public decimal? TaxInStoreCurrency { get; set; }
    public decimal? TotalInStoreCurrency { get; set; }
    public DateTime DateCreatedUtc { get; set; }
    public bool IsCancelled { get; set; }
    public DateTime? DateCancelledUtc { get; set; }
    public string? CancellationReason { get; set; }
    public InvoiceSource? Source { get; set; }
    public List<InvoiceNote>? Notes { get; set; }
    public Dictionary<string, object>? ExtendedData { get; set; }
}
