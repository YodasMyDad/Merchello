using Merchello.Core.DraftOrders.Models;

namespace Merchello.Core.DraftOrders.Dtos;

public class DraftOrderListItemDto
{
    public Guid Id { get; set; }
    public string DraftNumber { get; set; } = string.Empty;
    public DraftOrderStatus Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public string StatusCssClass { get; set; } = string.Empty;
    public Guid? CustomerId { get; set; }
    public string? CustomerName { get; set; }
    public string? CustomerEmail { get; set; }
    public string CurrencyCode { get; set; } = "USD";
    public string CurrencySymbol { get; set; } = "$";
    public decimal Total { get; set; }
    public string FormattedTotal { get; set; } = string.Empty;
    public int ItemCount { get; set; }
    public bool ReserveInventory { get; set; }
    public DateTime? PaymentLinkExpiresAtUtc { get; set; }
    public Guid? ConvertedInvoiceId { get; set; }
    public DateTime DateCreated { get; set; }
    public DateTime DateUpdated { get; set; }
}
