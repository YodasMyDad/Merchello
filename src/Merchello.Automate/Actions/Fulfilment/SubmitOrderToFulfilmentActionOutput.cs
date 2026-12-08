namespace Merchello.Automate.Actions.Fulfilment;

public sealed class SubmitOrderToFulfilmentActionOutput
{
    public Guid OrderId { get; init; }
    public bool Submitted { get; init; }
    public string Mode { get; init; } = string.Empty;
    public string? ProviderReference { get; init; }
    public string? OrderStatus { get; init; }
    public string? ErrorMessage { get; init; }
}
