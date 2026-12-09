using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Providers.Interfaces;
using Merchello.Core.Discounts.Providers.Models;

namespace Merchello.Core.Discounts.Services.Interfaces;

public interface IDiscountRuleProviderRegistry
{
    IReadOnlyList<IDiscountRuleProvider> GetAllProviders();
    IDiscountRuleProvider? GetProvider(string alias);
    DiscountRuleEvaluationResult EvaluateRuleTree(
        Discount discount,
        DiscountRuleNode rootNode,
        DiscountContext context,
        List<DiscountContextLineItem> candidateLineItems);
}
