using Merchello.Core.Discounts.Providers.Interfaces;
using Merchello.Core.Discounts.Providers.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Discounts.Providers.BuiltIn;

public class LineItemPropertyDiscountRule : IDiscountRuleProvider
{
    public string Alias => "line-item-property";
    public string DisplayName => "Line-Item Property (Funnel)";
    public string Description => "Filters basket line items whose ExtendedData key satisfies equals, contains, or exists (supports FUNNEL chaining).";
    public bool IsLineItemRule => true;
    public IReadOnlyList<string> SettingKeys => ["key", "operator", "value", "source"];

    public DiscountRuleEvaluationResult Evaluate(DiscountRuleEvaluationContext context)
    {
        if (!context.Settings.TryGetValue("key", out var key) || string.IsNullOrWhiteSpace(key))
        {
            return DiscountRuleEvaluationResult.Match(context.CandidateLineItems);
        }

        var trimmedKey = key.Trim();
        var op = context.Settings.TryGetValue("operator", out var o) ? o.Trim().ToLowerInvariant() : "equals";
        var source = context.Settings.TryGetValue("source", out var s) ? s.Trim().ToLowerInvariant() : "extendeddata";
        var evaluateCustomProperties = string.Equals(source, "customproperty", StringComparison.OrdinalIgnoreCase);
        context.Settings.TryGetValue("value", out var expected);

        var matched = context.CandidateLineItems.Where(li =>
        {
            string actual;
            if (evaluateCustomProperties)
            {
                if (li.CustomProperties == null || !li.CustomProperties.TryGetValue(trimmedKey, out var customVal))
                {
                    return false;
                }

                actual = customVal ?? string.Empty;
            }
            else
            {
                if (li.ExtendedData == null || !li.ExtendedData.TryGetValue(trimmedKey, out var rawVal))
                {
                    return false;
                }

                actual = rawVal.UnwrapJsonElement()?.ToString() ?? string.Empty;
            }

            return op switch
            {
                "exists" => !string.IsNullOrEmpty(actual),
                "contains" => !string.IsNullOrEmpty(expected) && actual.Contains(expected, StringComparison.OrdinalIgnoreCase),
                _ => string.Equals(actual, expected ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            };
        }).ToList();

        return matched.Count > 0
            ? DiscountRuleEvaluationResult.Match(matched)
            : DiscountRuleEvaluationResult.Fail($"No line items matched property '{trimmedKey}'.");
    }
}
