namespace Merchello.Automate.Actions.Customers;

public sealed class ManageCustomerSegmentActionOutput
{
    public Guid CustomerId { get; init; }
    public Guid SegmentId { get; init; }
    public string SegmentName { get; init; } = string.Empty;
    public string Mode { get; init; } = string.Empty;
}
