namespace Merchello.Core.Subscriptions.Models;

/// <summary>
/// Resolved selling plan selection for a product being added to a basket or priced on the storefront.
/// </summary>
public class ResolvedProductSellingPlan
{
    public bool IsValid { get; init; } = true;
    public string? ErrorMessage { get; init; }
    public bool IsSubscription { get; init; }
    public Guid? SellingPlanId { get; init; }
    public Guid? SellingPlanGroupId { get; init; }
    public string? SellingPlanName { get; init; }
    public BillingInterval? BillingInterval { get; init; }
    public int BillingIntervalCount { get; init; } = 1;
    public SellingPlanDiscountType PricingAdjustmentType { get; init; } = SellingPlanDiscountType.None;
    public decimal PricingAdjustmentValue { get; init; }
    public int TrialDays { get; init; }
    public bool IsZeroUpfrontTrial { get; init; }
    public string? StripePriceId { get; init; }
    public string? PayPalPlanId { get; init; }
    public string? BraintreePlanId { get; init; }

    public static ResolvedProductSellingPlan OneTime() => new() { IsValid = true, IsSubscription = false };

    public static ResolvedProductSellingPlan Invalid(string errorMessage) => new()
    {
        IsValid = false,
        ErrorMessage = errorMessage
    };
}
