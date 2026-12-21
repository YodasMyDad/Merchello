using Merchello.Core.Locality.Dtos;

namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Subscription record in a DSAR export.
/// </summary>
public class DsarSubscriptionDto
{
    public Guid Id { get; set; }

    public string PlanName { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    public string PaymentProviderAlias { get; set; } = string.Empty;

    public string BillingInterval { get; set; } = string.Empty;

    public int BillingIntervalCount { get; set; }

    public decimal Amount { get; set; }

    public string CurrencyCode { get; set; } = string.Empty;

    public int Quantity { get; set; }

    public DateTime? CurrentPeriodStartUtc { get; set; }

    public DateTime? CurrentPeriodEndUtc { get; set; }

    public DateTime? NextBillingDateUtc { get; set; }

    public DateTime? CancelledAtUtc { get; set; }

    public string? CancellationReason { get; set; }

    public AddressDto? ShippingAddress { get; set; }

    public DateTime DateCreatedUtc { get; set; }
}
