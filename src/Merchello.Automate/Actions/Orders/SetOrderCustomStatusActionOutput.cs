namespace Merchello.Automate.Actions.Orders;

public sealed class SetOrderCustomStatusActionOutput
{
    public Guid OrderId { get; init; }
    public string CoreOrderStatus { get; init; } = string.Empty;
    public Guid? CustomOrderStatusId { get; init; }
    public string? CustomOrderStatusAlias { get; init; }
    public string? CustomOrderStatusName { get; init; }

    /// <summary>
    /// Whether the core order status was to follow the custom status, but the order was on hold and stays on hold until
    /// somebody releases it. Only the custom status changed then.
    /// </summary>
    public bool OrderStayedOnHold { get; init; }
}
