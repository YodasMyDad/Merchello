using Merchello.Core.Shared.Extensions;
using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Factories;

/// <summary>
/// Factory for creating <see cref="SellingPlanGroup"/>, <see cref="SellingPlan"/>, and
/// <see cref="ProductRootSellingPlanGroup"/> entities.
/// </summary>
public class SellingPlanFactory
{
    public SellingPlanGroup CreateGroup(
        string name,
        Guid? storeId = null,
        string? merchantCode = null,
        string? description = null,
        bool allowOneTimePurchase = true,
        bool isActive = true,
        int sortOrder = 0)
    {
        var now = DateTime.UtcNow;
        return new SellingPlanGroup
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = storeId,
            Name = name.Trim(),
            MerchantCode = NormalizeOptionalString(merchantCode, 100),
            Description = NormalizeOptionalString(description, 1000),
            AllowOneTimePurchase = allowOneTimePurchase,
            IsActive = isActive,
            SortOrder = sortOrder,
            DateCreated = now,
            DateUpdated = now
        };
    }

    public SellingPlan CreatePlan(
        Guid sellingPlanGroupId,
        string name,
        BillingInterval billingInterval,
        int billingIntervalCount = 1,
        SellingPlanDiscountType pricingAdjustmentType = SellingPlanDiscountType.None,
        decimal pricingAdjustmentValue = 0m,
        int? trialDays = null,
        bool isZeroUpfrontTrial = false,
        string? description = null,
        string? stripePriceId = null,
        string? payPalPlanId = null,
        string? braintreePlanId = null,
        bool isActive = true,
        int sortOrder = 0,
        bool freeRenewalShipping = false)
    {
        var now = DateTime.UtcNow;
        var effectiveTrialDays = trialDays is > 0 ? trialDays.Value : (int?)null;
        return new SellingPlan
        {
            Id = GuidExtensions.NewSequentialGuid,
            SellingPlanGroupId = sellingPlanGroupId,
            Name = name.Trim(),
            Description = NormalizeOptionalString(description, 500),
            BillingInterval = billingInterval,
            BillingIntervalCount = Math.Max(1, billingIntervalCount),
            PricingAdjustmentType = pricingAdjustmentType,
            PricingAdjustmentValue = Math.Max(0m, pricingAdjustmentValue),
            TrialDays = effectiveTrialDays,
            IsZeroUpfrontTrial = effectiveTrialDays.HasValue && isZeroUpfrontTrial,
            StripePriceId = NormalizeOptionalString(stripePriceId, 200),
            PayPalPlanId = NormalizeOptionalString(payPalPlanId, 200),
            BraintreePlanId = NormalizeOptionalString(braintreePlanId, 200),
            FreeRenewalShipping = freeRenewalShipping,
            IsActive = isActive,
            SortOrder = sortOrder,
            DateCreated = now,
            DateUpdated = now
        };
    }

    public ProductRootSellingPlanGroup CreateProductLink(
        Guid productRootId,
        Guid sellingPlanGroupId,
        int sortOrder = 0) =>
        new()
        {
            ProductRootId = productRootId,
            SellingPlanGroupId = sellingPlanGroupId,
            SortOrder = sortOrder,
            DateCreated = DateTime.UtcNow
        };

    private static string? NormalizeOptionalString(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }
}
