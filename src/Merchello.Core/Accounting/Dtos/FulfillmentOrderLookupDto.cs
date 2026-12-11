using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Summary lookup details for a single warehouse-level fulfillment order.
/// Used by backoffice entity pickers to resolve an order GUID into human-readable details.
/// </summary>
public class FulfillmentOrderLookupDto
{
    public Guid Id { get; set; }
    public Guid InvoiceId { get; set; }
    public string InvoiceNumber { get; set; } = string.Empty;
    public string CustomerName { get; set; } = string.Empty;
    public string? CustomerEmail { get; set; }
    public Guid WarehouseId { get; set; }
    public string? WarehouseName { get; set; }
    public OrderStatus Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public string StatusCssClass { get; set; } = string.Empty;
    public string? CustomOrderStatusAlias { get; set; }
    public string? CustomOrderStatusName { get; set; }
    public int ItemCount { get; set; }
    public decimal ShippingCost { get; set; }
    public string CurrencyCode { get; set; } = string.Empty;
    public DateTime DateCreated { get; set; }
}
