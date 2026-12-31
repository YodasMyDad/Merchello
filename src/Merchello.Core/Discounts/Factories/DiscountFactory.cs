using System.Text.Json;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Discounts.Factories;

/// <summary>
/// Factory for creating Discount and related entity instances.
/// </summary>
public class DiscountFactory
{
    /// <summary>
    /// Creates a new Discount from parameters.
    /// </summary>
    public Discount Create(CreateDiscountParameters parameters)
    {
        var now = DateTime.UtcNow;
        var startsAt = parameters.StartsAt ?? now;

        // Determine initial status based on scheduling
        var status = parameters.EndsAt.HasValue && parameters.EndsAt.Value < now
            ? DiscountStatus.Expired
            : startsAt > now
                ? DiscountStatus.Scheduled
                : DiscountStatus.Active;

        var discount = new Discount
        {
            Id = parameters.RequestedId ?? GuidExtensions.NewSequentialGuid,
            Name = parameters.Name.Trim(),
            Description = parameters.Description?.Trim(),
            ShowInFeed = parameters.ShowInFeed,
            FeedPromotionName = parameters.FeedPromotionName?.Trim(),
            Status = status,
            Category = parameters.Category,
            Method = parameters.Method,
            Code = parameters.Method == DiscountMethod.Code
                ? (string.IsNullOrWhiteSpace(parameters.Code) ? null : parameters.Code.Trim().ToUpperInvariant())
                : null,
            ValueType = parameters.ValueType,
            Value = parameters.Value,
            StartsAt = startsAt,
            EndsAt = parameters.EndsAt,
            Timezone = parameters.Timezone,
            TotalUsageLimit = parameters.TotalUsageLimit,
            PerCustomerUsageLimit = parameters.PerCustomerUsageLimit,
            PerOrderUsageLimit = parameters.PerOrderUsageLimit,
            MaxDiscountAmount = parameters.MaxDiscountAmount,
            FirstOrderOnly = parameters.FirstOrderOnly,
            RequirementType = parameters.RequirementType,
            RequirementValue = parameters.RequirementValue,
            CanCombineWithProductDiscounts = parameters.CanCombineWithProductDiscounts,
            CanCombineWithOrderDiscounts = parameters.CanCombineWithOrderDiscounts,
            CanCombineWithShippingDiscounts = parameters.CanCombineWithShippingDiscounts,
            ApplyAfterTax = parameters.ApplyAfterTax,
            Priority = parameters.Priority,
            IsBulkCodePool = parameters.IsBulkCodePool,
            RewardType = parameters.RewardType,
            CreatedBy = parameters.CreatedBy,
            DateCreated = now,
            DateUpdated = now
        };

        discount.SetRuleTree(parameters.RuleTree);
        discount.SetCurrencyValues(parameters.CurrencyValues);
        discount.SetTiers(parameters.Tiers);
        discount.SetAllowedChannels(parameters.AllowedChannels);
        discount.SetAllowedMarketIds(parameters.AllowedMarketIds);
        return discount;
    }

    /// <summary>
    /// Creates a new DiscountTargetRule.
    /// </summary>
    public DiscountTargetRule CreateTargetRule(
        DiscountTargetType targetType,
        List<Guid>? targetIds,
        bool isExclusion = false)
    {
        return new DiscountTargetRule
        {
            TargetType = targetType,
            TargetIds = targetIds is { Count: > 0 }
                ? JsonSerializer.Serialize(targetIds)
                : null,
            IsExclusion = isExclusion
        };
    }

    /// <summary>
    /// Creates a new DiscountTargetRule from parameters.
    /// </summary>
    public DiscountTargetRule CreateTargetRule(CreateDiscountTargetRuleParameters parameters)
    {
        return CreateTargetRule(
            parameters.TargetType,
            parameters.TargetIds,
            parameters.IsExclusion);
    }

    /// <summary>
    /// Creates a new DiscountEligibilityRule.
    /// </summary>
    public DiscountEligibilityRule CreateEligibilityRule(
        DiscountEligibilityType eligibilityType,
        List<Guid>? eligibilityIds)
    {
        return new DiscountEligibilityRule
        {
            EligibilityType = eligibilityType,
            EligibilityIds = eligibilityIds is { Count: > 0 }
                ? JsonSerializer.Serialize(eligibilityIds)
                : null
        };
    }

    /// <summary>
    /// Creates a new DiscountEligibilityRule from parameters.
    /// </summary>
    public DiscountEligibilityRule CreateEligibilityRule(CreateDiscountEligibilityRuleParameters parameters)
    {
        return CreateEligibilityRule(
            parameters.EligibilityType,
            parameters.EligibilityIds);
    }

    /// <summary>
    /// Creates a new DiscountBuyXGetYConfig from parameters.
    /// </summary>
    public DiscountBuyXGetYConfig CreateBuyXGetYConfig(CreateBuyXGetYParameters parameters)
    {
        return new DiscountBuyXGetYConfig
        {
            BuyTriggerType = parameters.BuyTriggerType,
            BuyTriggerValue = parameters.BuyTriggerValue,
            BuyTargetType = parameters.BuyTargetType,
            BuyTargetIds = parameters.BuyTargetIds is { Count: > 0 }
                ? JsonSerializer.Serialize(parameters.BuyTargetIds)
                : null,
            GetQuantity = parameters.GetQuantity,
            GetTargetType = parameters.GetTargetType,
            GetTargetIds = parameters.GetTargetIds is { Count: > 0 }
                ? JsonSerializer.Serialize(parameters.GetTargetIds)
                : null,
            GetValueType = parameters.GetValueType,
            GetValue = parameters.GetValue,
            SelectionMethod = parameters.SelectionMethod
        };
    }

    /// <summary>
    /// Creates a new DiscountFreeShippingConfig from parameters.
    /// </summary>
    public DiscountFreeShippingConfig CreateFreeShippingConfig(CreateFreeShippingParameters parameters)
    {
        return new DiscountFreeShippingConfig
        {
            CountryScope = parameters.CountryScope,
            CountryCodes = parameters.CountryCodes is { Count: > 0 }
                ? JsonSerializer.Serialize(parameters.CountryCodes)
                : null,
            ExcludeRatesOverAmount = parameters.ExcludeRatesOverAmount,
            ExcludeRatesOverValue = parameters.ExcludeRatesOverValue,
            AllowedShippingOptionIds = parameters.AllowedShippingOptionIds is { Count: > 0 }
                ? JsonSerializer.Serialize(parameters.AllowedShippingOptionIds)
                : null
        };
    }

    /// <summary>
    /// Creates a unique bulk coupon code entity belonging to a discount pool.
    /// </summary>
    public DiscountCouponCode CreateBulkCouponCode(
        Guid discountId,
        string code,
        string? batchName = null,
        int maxRedemptions = 1,
        DateTime? expiresAtUtc = null)
    {
        return new DiscountCouponCode
        {
            Id = GuidExtensions.NewSequentialGuid,
            DiscountId = discountId,
            Code = code.Trim().ToUpperInvariant(),
            BatchName = string.IsNullOrWhiteSpace(batchName) ? null : batchName.Trim(),
            MaxRedemptions = Math.Max(1, maxRedemptions),
            RedemptionCount = 0,
            ExpiresAtUtc = expiresAtUtc,
            IsRevoked = false,
            DateCreated = DateTime.UtcNow
        };
    }
}
