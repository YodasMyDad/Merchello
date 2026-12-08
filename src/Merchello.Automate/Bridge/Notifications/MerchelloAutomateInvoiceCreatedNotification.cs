namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateInvoiceCreatedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid InvoiceId { get; init; }
    public required string InvoiceNumber { get; init; }
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
    public Guid? MemberKey { get; init; }
    public string SourceType { get; init; } = Merchello.Core.Constants.InvoiceSources.Web;
    public string Channel { get; init; } = string.Empty;
    public decimal SubTotal { get; init; }
    public decimal Tax { get; init; }
    public decimal Discount { get; init; }
    public decimal Total { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public decimal TotalInStoreCurrency { get; init; }
    public string StoreCurrencyCode { get; init; } = string.Empty;
    public decimal? PricingExchangeRate { get; init; }
    public int OrderCount { get; init; }
    public string? PurchaseOrder { get; init; }
    public DateTime DateCreatedUtc { get; init; }
}
