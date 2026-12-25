namespace Merchello.Core.Subscriptions.Services.Parameters;

/// <summary>
/// Staff set up the subscription of a paid order line.
/// </summary>
public class SetUpSubscriptionParameters
{
    public required Guid InvoiceId { get; init; }

    public required Guid LineItemId { get; init; }

    /// <summary>
    /// Whether staff looked at the payment provider and found no subscription for this order.
    /// </summary>
    public bool HasCheckedProvider { get; init; }

    public Guid? StaffId { get; init; }

    public string? StaffName { get; init; }
}
