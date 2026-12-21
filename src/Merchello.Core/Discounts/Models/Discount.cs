using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Discounts.Models;

/// <summary>
/// Represents a discount that can be applied to products, orders, or shipping.
/// </summary>
public class Discount
{
    /// <summary>
    /// Unique identifier for the discount.
    /// </summary>
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;
    public Guid? StoreId { get; set; }

    // =====================================================
    // Basic Info
    // =====================================================

    /// <summary>
    /// Display name of the discount.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Optional description of the discount.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Whether this discount should appear as a promotion in product feeds (e.g. Google Merchant Center).
    /// </summary>
    public bool ShowInFeed { get; set; }

    /// <summary>
    /// Optional promotion name for product feeds. When null, the discount Name is used.
    /// </summary>
    public string? FeedPromotionName { get; set; }

    /// <summary>
    /// Current status of the discount.
    /// </summary>
    public DiscountStatus Status { get; set; } = DiscountStatus.Draft;

    // =====================================================
    // Type & Method
    // =====================================================

    /// <summary>
    /// The category of discount (AmountOffProducts, BuyXGetY, etc.).
    /// </summary>
    public DiscountCategory Category { get; set; }

    /// <summary>
    /// How the discount is applied (Code or Automatic).
    /// </summary>
    public DiscountMethod Method { get; set; }

    /// <summary>
    /// The discount code for code-based discounts. Null for automatic discounts.
    /// </summary>
    public string? Code { get; set; }

    // =====================================================
    // Value
    // =====================================================

    /// <summary>
    /// The type of value (FixedAmount, Percentage, or Free).
    /// </summary>
    public DiscountValueType ValueType { get; set; }

    /// <summary>
    /// The discount value (e.g., 10 for 10% or £10).
    /// </summary>
    public decimal Value { get; set; }

    /// <summary>
    /// When true, the discount is calculated based on the after-tax total,
    /// then reverse-calculated to determine the pre-tax discount amount.
    /// The customer sees the expected saving (e.g., 10% off £120 = £12 saved).
    /// Default: false (discount applied to pre-tax subtotal).
    /// </summary>
    public bool ApplyAfterTax { get; set; }

    // =====================================================
    // Scheduling
    // =====================================================

    /// <summary>
    /// When the discount becomes active (UTC).
    /// </summary>
    public DateTime StartsAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When the discount expires (UTC). Null for no expiry.
    /// </summary>
    public DateTime? EndsAt { get; set; }

    /// <summary>
    /// Timezone for display purposes (e.g., "Europe/London").
    /// </summary>
    public string? Timezone { get; set; }

    // =====================================================
    // Limits
    // =====================================================

    /// <summary>
    /// Maximum total times this discount can be used. Null for unlimited.
    /// </summary>
    public int? TotalUsageLimit { get; set; }

    /// <summary>
    /// Maximum times a single customer can use this discount. Null for unlimited.
    /// </summary>
    public int? PerCustomerUsageLimit { get; set; }

    /// <summary>
    /// Maximum times this discount can be applied per order (for BOGO). Null for unlimited.
    /// </summary>
    public int? PerOrderUsageLimit { get; set; }

    /// <summary>
    /// Optional maximum discount amount cap per order/application in store currency. Null for unlimited.
    /// </summary>
    public decimal? MaxDiscountAmount { get; set; }

    /// <summary>
    /// When true, this discount is restricted to customers with no prior non-cancelled orders (checked by CustomerId and normalized email).
    /// </summary>
    public bool FirstOrderOnly { get; set; }

    // =====================================================
    // Minimum Requirements
    // =====================================================

    /// <summary>
    /// The type of minimum requirement (None, MinimumPurchaseAmount, or MinimumQuantity).
    /// </summary>
    public DiscountRequirementType RequirementType { get; set; } = DiscountRequirementType.None;

    /// <summary>
    /// The minimum value required (amount or quantity based on RequirementType).
    /// </summary>
    public decimal? RequirementValue { get; set; }

    // =====================================================
    // Combinations
    // =====================================================

    /// <summary>
    /// Whether this discount can be combined with product discounts.
    /// </summary>
    public bool CanCombineWithProductDiscounts { get; set; }

    /// <summary>
    /// Whether this discount can be combined with order discounts.
    /// </summary>
    public bool CanCombineWithOrderDiscounts { get; set; }

    /// <summary>
    /// Whether this discount can be combined with shipping discounts.
    /// </summary>
    public bool CanCombineWithShippingDiscounts { get; set; }

    // =====================================================
    // Priority
    // =====================================================

    /// <summary>
    /// Priority for applying discounts. Lower values = higher priority.
    /// </summary>
    public int Priority { get; set; } = 1000;

    // =====================================================
    // Audit
    // =====================================================

    /// <summary>
    /// Date the discount was created (UTC).
    /// </summary>
    public DateTime DateCreated { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Date the discount was last updated (UTC).
    /// </summary>
    public DateTime DateUpdated { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// The user who created this discount (optional).
    /// </summary>
    public Guid? CreatedBy { get; set; }

    // =====================================================
    // JSON Columns
    // =====================================================

    /// <summary>
    /// Serialized JSON for target rules.
    /// </summary>
    public string? TargetRulesJson { get; set; }

    /// <summary>
    /// Serialized JSON for eligibility rules.
    /// </summary>
    public string? EligibilityRulesJson { get; set; }

    /// <summary>
    /// Serialized JSON for Buy X Get Y configuration.
    /// </summary>
    public string? BuyXGetYConfigJson { get; set; }

    /// <summary>
    /// Serialized JSON for Free Shipping configuration.
    /// </summary>
    public string? FreeShippingConfigJson { get; set; }

    /// <summary>
    /// Serialized JSON for composable rule tree (Match ALL / Match ANY / FUNNEL).
    /// Null means standard legacy discount rule evaluation runs untouched.
    /// </summary>
    public string? RuleTreeJson { get; set; }

    /// <summary>
    /// Serialized JSON dictionary of per-currency fixed discount overrides (currencyCode -> amount).
    /// </summary>
    public string? CurrencyValuesJson { get; set; }

    /// <summary>
    /// Serialized JSON array of spend/quantity volume tiers.
    /// </summary>
    public string? TieredConfigJson { get; set; }

    /// <summary>
    /// Serialized JSON array of allowed sales channels (e.g. "web", "ucp", "draft", "api", "pos"). Null/empty means all channels.
    /// </summary>
    public string? AllowedChannelsJson { get; set; }

    /// <summary>
    /// Serialized JSON array of allowed Market IDs. Null/empty means all markets.
    /// </summary>
    public string? AllowedMarketIdsJson { get; set; }

    /// <summary>
    /// When true, individual unique coupon codes are stored in merchelloDiscountCouponCodes.
    /// </summary>
    public bool IsBulkCodePool { get; set; }

    /// <summary>
    /// Controls reward target (Standard product/order/shipping reward or PaymentFee surcharge waiver/reduction).
    /// </summary>
    public DiscountRewardType RewardType { get; set; } = DiscountRewardType.Standard;

    // =====================================================
    // Computed Properties (not mapped to DB)
    // =====================================================

    [NotMapped]
    public List<DiscountTargetRule> TargetRules =>
        string.IsNullOrEmpty(TargetRulesJson) ? [] :
        JsonSerializer.Deserialize<List<DiscountTargetRule>>(TargetRulesJson) ?? [];

    [NotMapped]
    public List<DiscountEligibilityRule> EligibilityRules =>
        string.IsNullOrEmpty(EligibilityRulesJson) ? [] :
        JsonSerializer.Deserialize<List<DiscountEligibilityRule>>(EligibilityRulesJson) ?? [];

    [NotMapped]
    public DiscountBuyXGetYConfig? BuyXGetYConfig =>
        string.IsNullOrEmpty(BuyXGetYConfigJson) ? null :
        JsonSerializer.Deserialize<DiscountBuyXGetYConfig>(BuyXGetYConfigJson);

    [NotMapped]
    public DiscountFreeShippingConfig? FreeShippingConfig =>
        string.IsNullOrEmpty(FreeShippingConfigJson) ? null :
        JsonSerializer.Deserialize<DiscountFreeShippingConfig>(FreeShippingConfigJson);

    [NotMapped]
    public DiscountRuleNode? RuleTree =>
        string.IsNullOrEmpty(RuleTreeJson) ? null :
        JsonSerializer.Deserialize<DiscountRuleNode>(RuleTreeJson);

    [NotMapped]
    public Dictionary<string, decimal> CurrencyValues =>
        string.IsNullOrEmpty(CurrencyValuesJson) ? [] :
        JsonSerializer.Deserialize<Dictionary<string, decimal>>(CurrencyValuesJson) ?? [];

    [NotMapped]
    public List<DiscountTier> Tiers =>
        string.IsNullOrEmpty(TieredConfigJson) ? [] :
        JsonSerializer.Deserialize<List<DiscountTier>>(TieredConfigJson) ?? [];

    [NotMapped]
    public List<string> AllowedChannels =>
        string.IsNullOrEmpty(AllowedChannelsJson) ? [] :
        JsonSerializer.Deserialize<List<string>>(AllowedChannelsJson) ?? [];

    [NotMapped]
    public List<Guid> AllowedMarketIds =>
        string.IsNullOrEmpty(AllowedMarketIdsJson) ? [] :
        JsonSerializer.Deserialize<List<Guid>>(AllowedMarketIdsJson) ?? [];

    // =====================================================
    // Setter Helpers
    // =====================================================

    public void SetTargetRules(List<DiscountTargetRule>? rules) =>
        TargetRulesJson = rules is { Count: > 0 } ? JsonSerializer.Serialize(rules) : null;

    public void SetEligibilityRules(List<DiscountEligibilityRule>? rules) =>
        EligibilityRulesJson = rules is { Count: > 0 } ? JsonSerializer.Serialize(rules) : null;

    public void SetBuyXGetYConfig(DiscountBuyXGetYConfig? config) =>
        BuyXGetYConfigJson = config != null ? JsonSerializer.Serialize(config) : null;

    public void SetFreeShippingConfig(DiscountFreeShippingConfig? config) =>
        FreeShippingConfigJson = config != null ? JsonSerializer.Serialize(config) : null;

    public void SetRuleTree(DiscountRuleNode? ruleTree) =>
        RuleTreeJson = ruleTree != null ? JsonSerializer.Serialize(ruleTree) : null;

    public void SetCurrencyValues(Dictionary<string, decimal>? currencyValues) =>
        CurrencyValuesJson = currencyValues is { Count: > 0 }
            ? JsonSerializer.Serialize(currencyValues.ToDictionary(
                k => k.Key.Trim().ToUpperInvariant(),
                v => v.Value))
            : null;

    public void SetTiers(List<DiscountTier>? tiers) =>
        TieredConfigJson = tiers is { Count: > 0 } ? JsonSerializer.Serialize(tiers) : null;

    public void SetAllowedChannels(List<string>? channels)
    {
        var normalized = channels?
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        AllowedChannelsJson = normalized is { Count: > 0 } ? JsonSerializer.Serialize(normalized) : null;
    }

    public void SetAllowedMarketIds(List<Guid>? marketIds)
    {
        var normalized = marketIds?
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();
        AllowedMarketIdsJson = normalized is { Count: > 0 } ? JsonSerializer.Serialize(normalized) : null;
    }
}
