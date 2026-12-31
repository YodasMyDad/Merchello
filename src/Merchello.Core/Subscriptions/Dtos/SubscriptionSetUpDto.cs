namespace Merchello.Core.Subscriptions.Dtos;

/// <summary>
/// The subscriptions of an order that were paid but not set up.
/// </summary>
public class SubscriptionSetUpDto
{
    public Guid InvoiceId { get; set; }

    public List<SubscriptionSetUpLineDto> Lines { get; set; } = [];
}
