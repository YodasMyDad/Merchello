using Merchello.Core.Discounts.Models;

namespace Merchello.Core.Discounts.Providers.Models;

public class DiscountRuleEvaluationContext
{
    public required Discount Discount { get; init; }
    public required DiscountContext DiscountContext { get; init; }
    public required List<DiscountContextLineItem> CandidateLineItems { get; init; }
    public Dictionary<string, string> Settings { get; init; } = [];
}
