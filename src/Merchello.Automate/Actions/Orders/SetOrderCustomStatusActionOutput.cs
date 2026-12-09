namespace Merchello.Automate.Actions.Orders;

public sealed class SetOrderCustomStatusActionOutput
{
    public Guid OrderId { get; init; }
    public string CoreOrderStatus { get; init; } = string.Empty;
    public Guid? CustomOrderStatusId { get; init; }
    public string? CustomOrderStatusAlias { get; init; }
    public string? CustomOrderStatusName { get; init; }
}
