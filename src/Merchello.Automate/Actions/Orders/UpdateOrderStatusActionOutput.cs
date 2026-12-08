namespace Merchello.Automate.Actions.Orders;

public sealed class UpdateOrderStatusActionOutput
{
    public Guid OrderId { get; init; }
    public string PreviousStatus { get; init; } = string.Empty;
    public string NewStatus { get; init; } = string.Empty;
    public bool Changed { get; init; }
}
