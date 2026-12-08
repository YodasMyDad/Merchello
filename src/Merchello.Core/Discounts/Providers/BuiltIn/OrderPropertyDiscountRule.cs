using Merchello.Core.Discounts.Providers.Interfaces;
using Merchello.Core.Discounts.Providers.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Discounts.Providers.BuiltIn;

public class OrderPropertyDiscountRule : IDiscountRuleProvider
{
    public string Alias => "order-property";
    public string DisplayName => "Order / Basket Property";
    public string Description => "Matches when an order or basket ExtendedData key satisfies equals, contains, or exists.";
    public IReadOnlyList<string> SettingKeys => ["key", "operator", "value"];

    public DiscountRuleEvaluationResult Evaluate(DiscountRuleEvaluationContext context)
    {
        if (!context.Settings.TryGetValue("key", out var key) || string.IsNullOrWhiteSpace(key))
        {
            return DiscountRuleEvaluationResult.Match(context.CandidateLineItems);
        }

        var data = context.DiscountContext.OrderExtendedData;
        var op = context.Settings.TryGetValue("operator", out var o) ? o.Trim().ToLowerInvariant() : "equals";
        context.Settings.TryGetValue("value", out var expected);

        if (data == null || !data.TryGetValue(key.Trim(), out var rawValue))
        {
            return DiscountRuleEvaluationResult.Fail($"Order property '{key}' was not present.");
        }

        var actual = rawValue.UnwrapJsonElement()?.ToString() ?? string.Empty;
        var isMatch = op switch
        {
            "exists" => !string.IsNullOrEmpty(actual),
            "contains" => !string.IsNullOrEmpty(expected) && actual.Contains(expected, StringComparison.OrdinalIgnoreCase),
            _ => string.Equals(actual, expected ?? string.Empty, StringComparison.OrdinalIgnoreCase)
        };

        return isMatch
            ? DiscountRuleEvaluationResult.Match(context.CandidateLineItems)
            : DiscountRuleEvaluationResult.Fail($"Order property '{key}' did not match.");
    }
}
