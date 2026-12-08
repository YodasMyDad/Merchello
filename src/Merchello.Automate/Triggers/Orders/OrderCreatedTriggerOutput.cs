namespace Merchello.Automate.Triggers.Orders;

public sealed class OrderCreatedTriggerOutput
{
    public Guid OrderId { get; init; }
    public Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public Guid WarehouseId { get; init; }
    public string? WarehouseName { get; init; }
    public string Status { get; init; } = string.Empty;
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
    public Guid? MemberKey { get; init; }
    public string SourceType { get; init; } = string.Empty;
    public decimal Total { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public decimal TotalInStoreCurrency { get; init; }
    public string StoreCurrencyCode { get; init; } = string.Empty;
    public decimal ShippingCost { get; init; }
    public int ItemCount { get; init; }
    public DateTime DateCreatedUtc { get; init; }
    public Guid? StoreId { get; init; }
    public string? StoreKey { get; init; }
}
