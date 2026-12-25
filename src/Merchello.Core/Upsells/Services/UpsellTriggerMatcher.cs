using Merchello.Core.Upsells.Models;

namespace Merchello.Core.Upsells.Services;

/// <summary>
/// Static utility for matching basket line items against upsell trigger rules.
/// Follows the DiscountTargetMatcher pattern.
/// </summary>
public static class UpsellTriggerMatcher
{
    /// <summary>
    /// Returns true if any line item matches any trigger rule.
    /// </summary>
    public static bool DoesBasketMatchTriggerRules(
        List<UpsellContextLineItem> lineItems,
        List<UpsellTriggerRule> rules)
    {
        if (lineItems.Count == 0 || rules.Count == 0)
            return false;

        return rules.Any(rule => DoesAnyLineItemMatchRule(lineItems, rule));
    }

    /// <summary>
    /// Gets line items that match the given trigger rules.
    /// </summary>
    public static List<UpsellContextLineItem> GetMatchingLineItems(
        List<UpsellContextLineItem> lineItems,
        List<UpsellTriggerRule> rules)
    {
        if (lineItems.Count == 0 || rules.Count == 0)
            return [];

        return lineItems
            .Where(li => rules.Any(rule => DoesLineItemMatchRule(li, rule)))
            .ToList();
    }

    /// <summary>
    /// Extracts specific filter values from matching line items based on ExtractFilterIds.
    /// Returns Dictionary of FilterGroupId -> Set of FilterIds found on matching products.
    /// Only includes filter values that are both specified in the rule AND present on the product.
    /// </summary>
    public static Dictionary<Guid, HashSet<Guid>> ExtractFilterValues(
        List<UpsellContextLineItem> matchingLineItems,
        List<UpsellTriggerRule> rules)
    {
        var extracted = new Dictionary<Guid, HashSet<Guid>>();

        foreach (var rule in rules)
        {
            var filterIds = rule.GetExtractFilterIdsList();
            if (filterIds.Count == 0) continue;

            var filterIdSet = filterIds.ToHashSet();

            foreach (var lineItem in matchingLineItems)
            {
                foreach (var (filterGroupId, groupFilterIds) in lineItem.FiltersByGroup)
                {
                    foreach (var filterId in groupFilterIds)
                    {
                        if (!filterIdSet.Contains(filterId)) continue;

                        if (!extracted.TryGetValue(filterGroupId, out var existingSet))
                        {
                            existingSet = [];
                            extracted[filterGroupId] = existingSet;
                        }

                        existingSet.Add(filterId);
                    }
                }
            }
        }

        return extracted;
    }

    /// <summary>
    /// The filter values of the trigger products that a recommended product must share, by filter group.
    /// </summary>
    public static List<(Guid FilterGroupId, HashSet<Guid> FilterIds)> GetFiltersToMatch(
        UpsellRecommendationRule recommendationRule,
        Dictionary<Guid, HashSet<Guid>> extractedFilters)
    {
        var matchFilterIds = recommendationRule.GetMatchFilterIdsList();
        return matchFilterIds.Count == 0
            ? extractedFilters.Select(kvp => (kvp.Key, kvp.Value)).ToList()
            : extractedFilters
                .Select(kvp => (kvp.Key, FilterIds: kvp.Value.Where(matchFilterIds.Contains).ToHashSet()))
                .Where(x => x.FilterIds.Count > 0)
                .ToList();
    }

    /// <summary>
    /// Whether the shopper's items still bring a product that a rule added for another item. Only a rule that matches
    /// the filters of its triggers can say no.
    /// </summary>
    public static bool StillRecommends(
        UpsellRule rule,
        List<UpsellContextLineItem> shopperItems,
        UpsellContextLineItem addedProduct)
    {
        if (rule.RecommendationRules.Count == 0 || rule.RecommendationRules.Any(r => !r.MatchTriggerFilters))
        {
            return true;
        }

        var extractedFilters = ExtractFilterValues(GetMatchingLineItems(shopperItems, rule.TriggerRules), rule.TriggerRules);
        return rule.RecommendationRules.Any(r => GetFiltersToMatch(r, extractedFilters)
            .All(group => addedProduct.FiltersByGroup.TryGetValue(group.FilterGroupId, out var filterIds) &&
                          filterIds.Any(group.FilterIds.Contains)));
    }

    /// <summary>
    /// Checks if the basket meets a cart value trigger condition.
    /// Fails closed if the trigger configuration is missing or malformed.
    /// </summary>
    public static bool DoesBasketMatchCartValueTrigger(
        List<UpsellContextLineItem> lineItems,
        UpsellTriggerRule rule)
    {
        if (!IsCartValueTrigger(rule.TriggerType))
            return false;

        if (!TryParseCartValueFromTriggerIds(rule.TriggerIds, rule.TriggerType, out var value, out var min, out var max))
            return false;

        var cartTotal = lineItems.Sum(li => li.UnitPrice * li.Quantity);

        return rule.TriggerType switch
        {
            UpsellTriggerType.MinimumCartValue => cartTotal >= value,
            UpsellTriggerType.MaximumCartValue => cartTotal <= value,
            UpsellTriggerType.CartValueBetween => cartTotal >= min && cartTotal <= max,
            _ => false
        };
    }

    private static bool DoesAnyLineItemMatchRule(List<UpsellContextLineItem> lineItems, UpsellTriggerRule rule)
    {
        if (IsCartValueTrigger(rule.TriggerType))
            return DoesBasketMatchCartValueTrigger(lineItems, rule);

        return lineItems.Any(li => DoesLineItemMatchRule(li, rule));
    }

    private static bool DoesLineItemMatchRule(UpsellContextLineItem lineItem, UpsellTriggerRule rule)
    {
        if (IsCartValueTrigger(rule.TriggerType) || lineItem.IsAddon)
            return false; // Cart value triggers don't match individual line items; add-ons only contribute to cart value

        var targetIds = rule.GetTriggerIdsList();
        if (targetIds.Count == 0) return false;

        return rule.TriggerType switch
        {
            UpsellTriggerType.ProductTypes =>
                lineItem.ProductTypeId.HasValue && targetIds.Contains(lineItem.ProductTypeId.Value),
            UpsellTriggerType.ProductFilters =>
                lineItem.ProductFilterIds.Any(fid => targetIds.Contains(fid)),
            UpsellTriggerType.Collections =>
                lineItem.CollectionIds.Any(cid => targetIds.Contains(cid)),
            UpsellTriggerType.SpecificProducts =>
                targetIds.Contains(lineItem.ProductId) || targetIds.Contains(lineItem.ProductRootId),
            UpsellTriggerType.Suppliers =>
                (lineItem.SupplierIds.Count > 0 && lineItem.SupplierIds.Any(sid => targetIds.Contains(sid))) ||
                (lineItem.SupplierId.HasValue && targetIds.Contains(lineItem.SupplierId.Value)),
            _ => false
        };
    }

    private static bool IsCartValueTrigger(UpsellTriggerType triggerType) =>
        triggerType is UpsellTriggerType.MinimumCartValue
            or UpsellTriggerType.MaximumCartValue
            or UpsellTriggerType.CartValueBetween;

    private static bool TryParseCartValueFromTriggerIds(
        string? triggerIds,
        UpsellTriggerType triggerType,
        out decimal value,
        out decimal min,
        out decimal max)
    {
        value = 0m;
        min = 0m;
        max = 0m;

        if (string.IsNullOrWhiteSpace(triggerIds))
            return false;

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(triggerIds);
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
                return false;

            if (triggerType == UpsellTriggerType.CartValueBetween)
            {
                if (root.TryGetProperty("min", out var minProp) &&
                    minProp.ValueKind == System.Text.Json.JsonValueKind.Number &&
                    minProp.TryGetDecimal(out min) &&
                    root.TryGetProperty("max", out var maxProp) &&
                    maxProp.ValueKind == System.Text.Json.JsonValueKind.Number &&
                    maxProp.TryGetDecimal(out max) &&
                    min <= max)
                {
                    return true;
                }

                return false;
            }

            if (root.TryGetProperty("value", out var valueProp) &&
                valueProp.ValueKind == System.Text.Json.JsonValueKind.Number &&
                valueProp.TryGetDecimal(out value))
            {
                return true;
            }
        }
        catch
        {
            // Fail closed on malformed JSON
        }

        return false;
    }
}
