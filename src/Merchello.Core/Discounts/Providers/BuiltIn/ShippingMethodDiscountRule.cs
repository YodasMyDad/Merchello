using Merchello.Core.Discounts.Providers.Interfaces;
using Merchello.Core.Discounts.Providers.Models;

namespace Merchello.Core.Discounts.Providers.BuiltIn;

public class ShippingMethodDiscountRule : IDiscountRuleProvider
{
    public string Alias => "shipping-method";
    public string DisplayName => "Shipping Method";
    public string Description => "Matches when checkout uses one of the specified shipping option IDs.";
    public IReadOnlyList<string> SettingKeys => ["shippingOptionIds"];

    public DiscountRuleEvaluationResult Evaluate(DiscountRuleEvaluationContext context)
    {
        if (!context.Settings.TryGetValue("shippingOptionIds", out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return DiscountRuleEvaluationResult.Match(context.CandidateLineItems);
        }

        var allowedIds = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => Guid.TryParse(s, out var g) ? g : (Guid?)null)
            .Where(g => g.HasValue)
            .Select(g => g!.Value)
            .ToHashSet();

        if (allowedIds.Count == 0)
        {
            return DiscountRuleEvaluationResult.Match(context.CandidateLineItems);
        }

        var selectedIds = new HashSet<Guid>(context.DiscountContext.SelectedShippingOptionIds);
        if (context.DiscountContext.SelectedShippingOptionId.HasValue)
        {
            selectedIds.Add(context.DiscountContext.SelectedShippingOptionId.Value);
        }

        return selectedIds.Count > 0 && selectedIds.Any(allowedIds.Contains)
            ? DiscountRuleEvaluationResult.Match(context.CandidateLineItems)
            : DiscountRuleEvaluationResult.Fail("Selected shipping method does not qualify for this discount.");
    }
}
