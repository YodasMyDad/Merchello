using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Providers.Interfaces;
using Merchello.Core.Discounts.Providers.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Shared.Reflection;

namespace Merchello.Core.Discounts.Services;

/// <summary>
/// Discovers all IDiscountRuleProvider implementations via ExtensionManager and evaluates
/// composable Match ALL, Match ANY, and sequential FUNNEL rule trees.
/// </summary>
public class DiscountRuleProviderRegistry(
    ExtensionManager extensionManager,
    IServiceProvider serviceProvider) : IDiscountRuleProviderRegistry
{
    private List<IDiscountRuleProvider>? _cachedProviders;

    public IReadOnlyList<IDiscountRuleProvider> GetAllProviders()
    {
        if (_cachedProviders != null)
        {
            return _cachedProviders;
        }

        var discovered = extensionManager
            .GetInstances<IDiscountRuleProvider>(predicate: null, useCaching: true, serviceProvider: serviceProvider)
            .Where(p => p != null && !string.IsNullOrWhiteSpace(p.Alias))
            .GroupBy(p => p!.Alias, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First()!)
            .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _cachedProviders = discovered;
        return _cachedProviders;
    }

    public IDiscountRuleProvider? GetProvider(string alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return null;
        }

        return GetAllProviders().FirstOrDefault(p =>
            string.Equals(p.Alias, alias.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public DiscountRuleEvaluationResult EvaluateRuleTree(
        Discount discount,
        DiscountRuleNode rootNode,
        DiscountContext context,
        List<DiscountContextLineItem> candidateLineItems)
    {
        return EvaluateNode(discount, rootNode, context, candidateLineItems);
    }

    private DiscountRuleEvaluationResult EvaluateNode(
        Discount discount,
        DiscountRuleNode node,
        DiscountContext context,
        List<DiscountContextLineItem> currentItems)
    {
        DiscountRuleEvaluationResult raw;

        if (string.Equals(node.NodeType, "Rule", StringComparison.OrdinalIgnoreCase))
        {
            var provider = GetProvider(node.RuleAlias ?? string.Empty);
            if (provider == null)
            {
                raw = DiscountRuleEvaluationResult.Fail($"Unknown discount rule provider '{node.RuleAlias}'.");
            }
            else
            {
                raw = provider.Evaluate(new DiscountRuleEvaluationContext
                {
                    Discount = discount,
                    DiscountContext = context,
                    CandidateLineItems = currentItems,
                    Settings = node.Settings ?? []
                });
            }
        }
        else
        {
            raw = EvaluateGroup(discount, node, context, currentItems);
        }

        if (!node.Negate)
        {
            return raw;
        }

        if (!raw.IsMatch)
        {
            return DiscountRuleEvaluationResult.Match(currentItems);
        }

        // For negated line-item rules that matched only a subset of candidate items, return the unmatched items
        // rather than failing the entire basket.
        if (raw.MatchedLineItems != null && raw.MatchedLineItems.Count < currentItems.Count)
        {
            var matchedIds = raw.MatchedLineItems.Select(i => i.LineItemId).ToHashSet();
            var remaining = currentItems.Where(i => !matchedIds.Contains(i.LineItemId)).ToList();
            return remaining.Count > 0
                ? DiscountRuleEvaluationResult.Match(remaining)
                : DiscountRuleEvaluationResult.Fail("Negated rule matched all candidate items.");
        }

        return DiscountRuleEvaluationResult.Fail("Negated rule matched.");
    }

    private DiscountRuleEvaluationResult EvaluateGroup(
        Discount discount,
        DiscountRuleNode group,
        DiscountContext context,
        List<DiscountContextLineItem> currentItems)
    {
        if (group.Children == null || group.Children.Count == 0)
        {
            return DiscountRuleEvaluationResult.Match(currentItems);
        }

        switch (group.Operator)
        {
            case DiscountRuleGroupOperator.Funnel:
            {
                var workingItems = currentItems.ToList();
                foreach (var child in group.Children)
                {
                    var childRes = EvaluateNode(discount, child, context, workingItems);
                    if (!childRes.IsMatch)
                    {
                        return DiscountRuleEvaluationResult.Fail(childRes.FailureReason);
                    }

                    if (childRes.MatchedLineItems != null)
                    {
                        workingItems = childRes.MatchedLineItems;
                        if (workingItems.Count == 0)
                        {
                            return DiscountRuleEvaluationResult.Fail("No items remained after funnel filtering.");
                        }
                    }
                }

                return DiscountRuleEvaluationResult.Match(workingItems);
            }

            case DiscountRuleGroupOperator.Any:
            {
                var matchedIds = new HashSet<Guid>();
                var matchedItems = new List<DiscountContextLineItem>();
                var anyMatched = false;
                string? lastFailure = null;

                foreach (var child in group.Children)
                {
                    var childRes = EvaluateNode(discount, child, context, currentItems);
                    if (childRes.IsMatch)
                    {
                        anyMatched = true;
                        var items = childRes.MatchedLineItems ?? currentItems;
                        foreach (var item in items)
                        {
                            if (matchedIds.Add(item.LineItemId))
                            {
                                matchedItems.Add(item);
                            }
                        }
                    }
                    else
                    {
                        lastFailure = childRes.FailureReason;
                    }
                }

                return anyMatched
                    ? DiscountRuleEvaluationResult.Match(matchedItems)
                    : DiscountRuleEvaluationResult.Fail(lastFailure ?? "None of the discount rules matched.");
            }

            default: // All
            {
                var intersection = currentItems.ToList();
                var anyLineNarrowing = false;
                foreach (var child in group.Children)
                {
                    var childRes = EvaluateNode(discount, child, context, intersection);
                    if (!childRes.IsMatch)
                    {
                        return DiscountRuleEvaluationResult.Fail(childRes.FailureReason);
                    }

                    if (childRes.MatchedLineItems != null)
                    {
                        anyLineNarrowing = true;
                        var ids = childRes.MatchedLineItems.Select(x => x.LineItemId).ToHashSet();
                        intersection = intersection.Where(x => ids.Contains(x.LineItemId)).ToList();
                        if (intersection.Count == 0)
                        {
                            return DiscountRuleEvaluationResult.Fail("No items matched all discount rules.");
                        }
                    }
                }

                return anyLineNarrowing && intersection.Count == 0
                    ? DiscountRuleEvaluationResult.Fail("No items matched all discount rules.")
                    : DiscountRuleEvaluationResult.Match(intersection);
            }
        }
    }
}
