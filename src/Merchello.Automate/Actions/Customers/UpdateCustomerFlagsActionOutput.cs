namespace Merchello.Automate.Actions.Customers;

public sealed class UpdateCustomerFlagsActionOutput
{
    public Guid CustomerId { get; init; }
    public bool IsFlagged { get; init; }
    public bool AcceptsMarketing { get; init; }
    public bool TaxExempt { get; init; }
    public bool Changed { get; init; }
}
