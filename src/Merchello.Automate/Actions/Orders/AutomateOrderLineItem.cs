namespace Merchello.Automate.Actions.Orders;

public sealed class AutomateOrderLineItem
{
    public Guid LineItemId { get; init; }
    public Guid? ProductId { get; init; }
    public string? Sku { get; init; }
    public string? Name { get; init; }
    public string LineItemType { get; init; } = string.Empty;
    public int Quantity { get; init; }
    public decimal Amount { get; init; }
    public decimal? AmountInStoreCurrency { get; init; }
}
