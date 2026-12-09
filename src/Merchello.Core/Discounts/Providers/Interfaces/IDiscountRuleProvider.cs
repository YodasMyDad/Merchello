using Merchello.Core.Discounts.Providers.Models;

namespace Merchello.Core.Discounts.Providers.Interfaces;

/// <summary>
/// Pluggable discount rule provider discovered via ExtensionManager.
/// Supports both order-level rules and line-item-level rules (for sequential FUNNEL filtering).
/// </summary>
public interface IDiscountRuleProvider
{
    string Alias { get; }
    string DisplayName { get; }
    string Description { get; }
    bool IsLineItemRule => false;
    IReadOnlyList<string> SettingKeys => [];
    DiscountRuleEvaluationResult Evaluate(DiscountRuleEvaluationContext context);
}
