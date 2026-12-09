namespace Merchello.Automate.Actions.Customers;

public sealed class AddCustomerTagActionOutput
{
    public Guid CustomerId { get; init; }
    public string Tag { get; init; } = string.Empty;
    public string Mode { get; init; } = string.Empty;
    public bool Changed { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
}
