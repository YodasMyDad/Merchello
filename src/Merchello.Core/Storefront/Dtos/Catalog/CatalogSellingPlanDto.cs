using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Storefront.Dtos.Catalog;

public class CatalogSellingPlanDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public BillingInterval BillingInterval { get; set; }
    public int BillingIntervalCount { get; set; } = 1;
    public SellingPlanDiscountType PricingAdjustmentType { get; set; }
    public decimal PricingAdjustmentValue { get; set; }
    public int? TrialDays { get; set; }
    public bool IsZeroUpfrontTrial { get; set; }

    /// <summary>
    /// How renewals of a physical product are delivered: <c>"Free"</c>, <c>"Charged"</c> on top of the renewal price, or
    /// <c>"InPlanPrice"</c>. Null for a digital product.
    /// </summary>
    public string? RenewalShipping { get; set; }

    public int SortOrder { get; set; }
}
