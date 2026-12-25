using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Dtos;

public class SellingPlanDto
{
    public Guid Id { get; set; }
    public Guid SellingPlanGroupId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public BillingInterval BillingInterval { get; set; }
    public int BillingIntervalCount { get; set; } = 1;
    public SellingPlanDiscountType PricingAdjustmentType { get; set; }
    public decimal PricingAdjustmentValue { get; set; }
    public int? TrialDays { get; set; }
    public bool IsZeroUpfrontTrial { get; set; }
    public string? StripePriceId { get; set; }
    public string? PayPalPlanId { get; set; }
    public string? BraintreePlanId { get; set; }

    /// <summary>
    /// Whether renewals of physical products are delivered free of charge.
    /// </summary>
    public bool FreeRenewalShipping { get; set; }

    public bool IsActive { get; set; }
    public int SortOrder { get; set; }
    public DateTime DateCreated { get; set; }
    public DateTime DateUpdated { get; set; }
}
