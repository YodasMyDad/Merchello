using Merchello.Core.Accounting.Models;
using Merchello.Core.Discounts.Models;

namespace Merchello.Core.Discounts.Dtos;

/// <summary>
/// DTO for updating a discount via API.
/// </summary>
public class UpdateDiscountDto
{
    /// <summary>
    /// The <c>dateUpdated</c> of the discount that was loaded for editing. The save is refused when the discount has changed
    /// since. Leave it out to save without that check.
    /// </summary>
    public DateTime? DateUpdated { get; set; }

    public string? Name { get; set; }
    public string? Description { get; set; }
    public bool? ShowInFeed { get; set; }
    public string? FeedPromotionName { get; set; }
    public string? Code { get; set; }
    public DiscountValueType? ValueType { get; set; }
    public decimal? Value { get; set; }
    public DateTime? StartsAt { get; set; }
    public DateTime? EndsAt { get; set; }
    public bool ClearEndsAt { get; set; }
    public string? Timezone { get; set; }
    public int? TotalUsageLimit { get; set; }
    public bool ClearTotalUsageLimit { get; set; }
    public int? PerCustomerUsageLimit { get; set; }
    public bool ClearPerCustomerUsageLimit { get; set; }
    public int? PerOrderUsageLimit { get; set; }
    public bool ClearPerOrderUsageLimit { get; set; }
    public DiscountRequirementType? RequirementType { get; set; }
    public decimal? RequirementValue { get; set; }
    public bool? CanCombineWithProductDiscounts { get; set; }
    public bool? CanCombineWithOrderDiscounts { get; set; }
    public bool? CanCombineWithShippingDiscounts { get; set; }
    public bool? ApplyAfterTax { get; set; }
    public int? Priority { get; set; }
    public List<CreateDiscountTargetRuleDto>? TargetRules { get; set; }
    public List<CreateDiscountEligibilityRuleDto>? EligibilityRules { get; set; }
    public CreateBuyXGetYConfigDto? BuyXGetYConfig { get; set; }
    public CreateFreeShippingConfigDto? FreeShippingConfig { get; set; }
    public DiscountRuleNode? RuleTree { get; set; }
    public bool ClearRuleTree { get; set; }
    public Dictionary<string, decimal>? CurrencyValues { get; set; }
    public bool ClearCurrencyValues { get; set; }
    public List<DiscountTier>? Tiers { get; set; }
    public bool ClearTiers { get; set; }
    public bool? IsBulkCodePool { get; set; }
    public DiscountRewardType? RewardType { get; set; }
    public decimal? MaxDiscountAmount { get; set; }
    public bool ClearMaxDiscountAmount { get; set; }
    public bool? FirstOrderOnly { get; set; }
    public List<string>? AllowedChannels { get; set; }
    public bool ClearAllowedChannels { get; set; }
    public List<Guid>? AllowedMarketIds { get; set; }
    public bool ClearAllowedMarketIds { get; set; }
}
