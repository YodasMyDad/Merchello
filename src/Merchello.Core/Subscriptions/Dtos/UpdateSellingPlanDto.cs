using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Dtos;

public class UpdateSellingPlanDto
{
    public Guid? Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public BillingInterval BillingInterval { get; set; } = BillingInterval.Monthly;
    public int BillingIntervalCount { get; set; } = 1;
    public SellingPlanDiscountType PricingAdjustmentType { get; set; } = SellingPlanDiscountType.None;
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

    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
}
