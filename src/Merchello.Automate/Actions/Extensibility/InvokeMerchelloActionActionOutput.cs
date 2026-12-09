namespace Merchello.Automate.Actions.Extensibility;

public sealed class InvokeMerchelloActionActionOutput
{
    public string ActionKey { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public bool Succeeded { get; init; }
    public string? Message { get; init; }
}
