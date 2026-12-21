using Merchello.Core.Accounting.Models;
using Merchello.Core.Discounts.Models;

namespace Merchello.Core.Discounts.Dtos;

/// <summary>
/// DTO for creating a discount via API.
/// </summary>
public class CreateDiscountDto
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool ShowInFeed { get; set; }
    public string? FeedPromotionName { get; set; }
    public DiscountCategory Category { get; set; }
    public DiscountMethod Method { get; set; }
    public string? Code { get; set; }
    public DiscountValueType ValueType { get; set; }
    public decimal Value { get; set; }
    public DateTime? StartsAt { get; set; }
    public DateTime? EndsAt { get; set; }
    public string? Timezone { get; set; }
    public int? TotalUsageLimit { get; set; }
    public int? PerCustomerUsageLimit { get; set; }
    public int? PerOrderUsageLimit { get; set; }
    public DiscountRequirementType RequirementType { get; set; }
    public decimal? RequirementValue { get; set; }
    public bool CanCombineWithProductDiscounts { get; set; }
    public bool CanCombineWithOrderDiscounts { get; set; }
    public bool CanCombineWithShippingDiscounts { get; set; }
    public bool ApplyAfterTax { get; set; }
    public int Priority { get; set; } = 1000;
    public List<CreateDiscountTargetRuleDto>? TargetRules { get; set; }
    public List<CreateDiscountEligibilityRuleDto>? EligibilityRules { get; set; }
    public CreateBuyXGetYConfigDto? BuyXGetYConfig { get; set; }
    public CreateFreeShippingConfigDto? FreeShippingConfig { get; set; }
    public DiscountRuleNode? RuleTree { get; set; }
    public Dictionary<string, decimal>? CurrencyValues { get; set; }
    public List<DiscountTier>? Tiers { get; set; }
    public bool IsBulkCodePool { get; set; }
    public DiscountRewardType RewardType { get; set; } = DiscountRewardType.Standard;
    public decimal? MaxDiscountAmount { get; set; }
    public bool FirstOrderOnly { get; set; }
    public List<string>? AllowedChannels { get; set; }
    public List<Guid>? AllowedMarketIds { get; set; }
}
