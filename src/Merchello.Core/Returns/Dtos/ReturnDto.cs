using Merchello.Core.Returns.Models;

namespace Merchello.Core.Returns.Dtos;

public class ReturnDto
{
    public Guid Id { get; set; }
    public Guid? StoreId { get; set; }
    public string? StoreName { get; set; }
    public Guid InvoiceId { get; set; }
    public string InvoiceNumber { get; set; } = string.Empty;
    public Guid? OrderId { get; set; }
    public Guid CustomerId { get; set; }
    public string? CustomerName { get; set; }
    public string? CustomerEmail { get; set; }
    public string RmaNumber { get; set; } = string.Empty;
    public ReturnStatus Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public string StatusCssClass { get; set; } = string.Empty;
    public ReturnType ReturnType { get; set; }
    public string ReturnTypeLabel { get; set; } = string.Empty;
    public decimal RefundAmount { get; set; }
    public string FormattedRefundAmount { get; set; } = string.Empty;
    public decimal RestockingFee { get; set; }
    public string CurrencyCode { get; set; } = "USD";
    public string CurrencySymbol { get; set; } = "$";
    public decimal? RefundAmountInStoreCurrency { get; set; }
    public int ItemCount { get; set; }
    public DateTime DateRequested { get; set; }
    public DateTime? DateApproved { get; set; }
    public DateTime? DateRejected { get; set; }
    public DateTime? DateInTransit { get; set; }
    public DateTime? DateReceived { get; set; }
    public DateTime? DateCompleted { get; set; }
    public DateTime? DateCancelled { get; set; }
}
