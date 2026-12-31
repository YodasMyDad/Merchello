using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Dtos;

/// <summary>
/// An order line whose subscription was paid but not set up.
/// </summary>
public class SubscriptionSetUpLineDto
{
    public Guid LineItemId { get; set; }

    public string Name { get; set; } = string.Empty;

    public int Quantity { get; set; }

    public SubscriptionSetUpStatus Status { get; set; }

    public string StatusLabel { get; set; } = string.Empty;

    public string StatusCssClass { get; set; } = string.Empty;

    /// <summary>
    /// What went wrong, for staff.
    /// </summary>
    public string? Message { get; set; }

    public DateTime? LastAttemptUtc { get; set; }

    /// <summary>
    /// Whether staff can set the subscription up now.
    /// </summary>
    public bool CanSetUp { get; set; }

    /// <summary>
    /// Whether staff first have to look for the subscription in the payment provider's own dashboard.
    /// </summary>
    public bool RequiresProviderCheck { get; set; }
}
