using Merchello.Core.Locality.Dtos;
using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Dtos;

public class SubscriptionListItemDto
{
    public Guid Id { get; set; }
    public Guid? StoreId { get; set; }
    public Guid CustomerId { get; set; }
    public string CustomerEmail { get; set; } = string.Empty;
    public string CustomerName { get; set; } = string.Empty;
    public Guid ProductId { get; set; }
    public Guid? SellingPlanId { get; set; }
    public string? SellingPlanName { get; set; }
    public string PlanName { get; set; } = string.Empty;
    public string PaymentProviderAlias { get; set; } = string.Empty;
    public string ProviderSubscriptionId { get; set; } = string.Empty;
    public Guid? SavedPaymentMethodId { get; set; }
    public string? SavedPaymentMethodLabel { get; set; }
    public SubscriptionStatus Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public string StatusCssClass { get; set; } = "default";
    public BillingInterval BillingInterval { get; set; }
    public int BillingIntervalCount { get; set; }
    public decimal Amount { get; set; }
    public string CurrencyCode { get; set; } = "USD";
    public decimal? AmountInStoreCurrency { get; set; }
    public int Quantity { get; set; }
    public bool HasTrial { get; set; }
    public DateTime? TrialEndsAt { get; set; }
    public DateTime? CurrentPeriodStart { get; set; }
    public DateTime? CurrentPeriodEnd { get; set; }
    public DateTime? NextBillingDate { get; set; }
    public int SkippedBillingCyclesCount { get; set; }
    public DateTime? NextDeliverySkippedUntilUtc { get; set; }
    public bool CancelAtPeriodEnd { get; set; }
    public bool IsPaused { get; set; }
    public bool IsDigitalProduct { get; set; }
    public AddressDto? ShippingAddress { get; set; }

    /// <summary>
    /// What each renewal charges for delivery, tax included. Null when it charges nothing extra.
    /// </summary>
    public decimal? EstimatedShippingCost { get; set; }

    /// <summary>
    /// The whole amount of a renewal: price, quantity and delivery.
    /// </summary>
    public decimal RenewalTotal { get; set; }

    /// <summary>
    /// Whether delivery is free on renewals.
    /// </summary>
    public bool HasFreeRenewalShipping { get; set; }

    /// <summary>
    /// The renewal amount after a change that the customer still has to approve at the payment provider. Null when nothing
    /// waits.
    /// </summary>
    public decimal? PendingRenewalTotal { get; set; }

    public string? ShippingServiceName { get; set; }
    public int PaymentFailureCount { get; set; }
    public string? ApprovalRedirectUrl { get; set; }
    public SubscriptionProviderCapabilitiesDto? Capabilities { get; set; }
    public DateTime DateCreated { get; set; }
}
