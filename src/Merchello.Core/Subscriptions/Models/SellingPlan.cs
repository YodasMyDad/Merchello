using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Subscriptions.Models;

/// <summary>
/// Individual recurring option within a <see cref="SellingPlanGroup"/> (e.g., "Deliver every month — Save 15%").
/// </summary>
public class SellingPlan
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid SellingPlanGroupId { get; set; }

    public virtual SellingPlanGroup? SellingPlanGroup { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public BillingInterval BillingInterval { get; set; } = BillingInterval.Monthly;

    public int BillingIntervalCount { get; set; } = 1;

    public SellingPlanDiscountType PricingAdjustmentType { get; set; } = SellingPlanDiscountType.None;

    /// <summary>
    /// Percentage (0–100) for <see cref="SellingPlanDiscountType.Percentage"/>, or store-currency amount
    /// for <see cref="SellingPlanDiscountType.FixedAmount"/> / <see cref="SellingPlanDiscountType.FixedPrice"/>.
    /// </summary>
    public decimal PricingAdjustmentValue { get; set; }

    /// <summary>
    /// Optional free trial length in days.
    /// </summary>
    public int? TrialDays { get; set; }

    /// <summary>
    /// When <see langword="true"/> and <see cref="TrialDays"/> &gt; 0, checkout collects a vaulted payment method
    /// with $0 due today for this item and begins recurring charges when the trial ends.
    /// </summary>
    public bool IsZeroUpfrontTrial { get; set; }

    /// <summary>
    /// Optional explicit Stripe Price ID override for this selling plan.
    /// </summary>
    public string? StripePriceId { get; set; }

    /// <summary>
    /// Optional explicit PayPal Billing Plan ID override for this selling plan.
    /// </summary>
    public string? PayPalPlanId { get; set; }

    /// <summary>
    /// Optional explicit Braintree Plan ID override for this selling plan.
    /// </summary>
    public string? BraintreePlanId { get; set; }

    /// <summary>
    /// When <see langword="true"/>, renewals of physical products are delivered free of charge. Otherwise every renewal
    /// charges the delivery cost of the renewal order.
    /// </summary>
    public bool FreeRenewalShipping { get; set; }

    public bool IsActive { get; set; } = true;

    public int SortOrder { get; set; }

    public DateTime DateCreated { get; set; } = DateTime.UtcNow;

    public DateTime DateUpdated { get; set; } = DateTime.UtcNow;
}
