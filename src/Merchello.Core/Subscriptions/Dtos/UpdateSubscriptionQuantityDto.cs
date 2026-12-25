namespace Merchello.Core.Subscriptions.Dtos;

public class UpdateSubscriptionQuantityDto
{
    public int Quantity { get; set; } = 1;

    /// <summary>
    /// The total of each renewal that the customer agreed to. Optional: when it is not what the new quantity costs, the
    /// answer is 409 with the right total and nothing is changed.
    /// </summary>
    public decimal? ConfirmedRenewalTotal { get; set; }
}
