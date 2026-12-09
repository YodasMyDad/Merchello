namespace Merchello.Automate.Actions.Customers;

public sealed class CheckCustomerSegmentActionOutput
{
    public Guid CustomerId { get; init; }
    public Guid SegmentId { get; init; }
    public string? SegmentName { get; init; }
    public bool IsMember { get; init; }
}
