using Merchello.Core.Discounts.Models;

namespace Merchello.Core.Discounts.Providers.Models;

public class DiscountRuleEvaluationResult
{
    public bool IsMatch { get; init; }
    public List<DiscountContextLineItem>? MatchedLineItems { get; init; }
    public string? FailureReason { get; init; }

    public static DiscountRuleEvaluationResult Match(List<DiscountContextLineItem>? matchedLineItems = null) => new()
    {
        IsMatch = true,
        MatchedLineItems = matchedLineItems
    };

    public static DiscountRuleEvaluationResult Fail(string? reason = null) => new()
    {
        IsMatch = false,
        FailureReason = reason
    };
}
