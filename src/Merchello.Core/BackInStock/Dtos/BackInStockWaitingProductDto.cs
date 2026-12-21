namespace Merchello.Core.BackInStock.Dtos;

public class BackInStockWaitingProductDto
{
    public Guid ProductId { get; set; }
    public Guid ProductRootId { get; set; }
    public string ProductName { get; set; } = string.Empty;
    public string? VariantName { get; set; }
    public string? Sku { get; set; }
    public int ActiveSubscriberCount { get; set; }
    public DateTime OldestSubscriptionUtc { get; set; }
}
