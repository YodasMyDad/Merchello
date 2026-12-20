using Merchello.Core.Accounting.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.Discounts.Services.Calculators;

/// <summary>
/// Calculator for Buy X Get Y discount calculations.
/// </summary>
public class BuyXGetYCalculator(ICurrencyService currencyService) : IBuyXGetYCalculator
{
    /// <inheritdoc />
    public DiscountCalculationResult Calculate(Discount discount, DiscountContext context)
    {
        var result = new DiscountCalculationResult
        {
            Success = true,
            Discount = discount
        };

        var config = discount.BuyXGetYConfig;
        if (config == null)
        {
            return DiscountCalculationResult.Failed("Buy X Get Y configuration is missing.");
        }

        // Guard against invalid/zero trigger or get quantity (prevents division by zero)
        if (config.BuyTriggerValue <= 0 || config.GetQuantity <= 0)
        {
            return result;
        }

        // Exclude add-on line items from BOGO Buy and Get pools so cheap add-ons
        // cannot qualify as "Buy X" items to discount higher-priced parent products.
        var eligibleItems = context.LineItems.Where(li => !li.IsAddon).ToList();
        if (eligibleItems.Count == 0)
        {
            return result;
        }

        // Preserve any exclusion rules configured on the discount itself.
        var exclusionRules = discount.TargetRules.Where(r => r.IsExclusion).ToList();

        // Step 1: Get qualifying "Buy" items
        var buyTargetRules = CreateTargetRulesFromConfig(config.BuyTargetType, config.GetBuyTargetIdsList(), exclusionRules);
        var buyItems = DiscountTargetMatcher.GetMatchingLineItems(eligibleItems, buyTargetRules);

        if (buyItems.Count == 0)
        {
            return result; // No qualifying buy items
        }

        // Step 2: Get qualifying "Get" items
        var getTargetRules = CreateTargetRulesFromConfig(config.GetTargetType, config.GetGetTargetIdsList(), exclusionRules);
        var getItems = DiscountTargetMatcher.GetMatchingLineItems(eligibleItems, getTargetRules);

        if (getItems.Count == 0)
        {
            return result; // No qualifying get items
        }

        // Step 3: Check for overlap between buy and get items
        var buyItemIds = buyItems.Select(b => b.LineItemId).ToHashSet();
        var getItemIds = getItems.Select(g => g.LineItemId).ToHashSet();
        var hasOverlap = getItems.Any(g => buyItemIds.Contains(g.LineItemId));

        // Step 4: Calculate raw triggers earned before overlap reservation
        var rawTriggers = config.BuyTriggerType switch
        {
            BuyXTriggerType.MinimumQuantity =>
                (int)Math.Floor(buyItems.Sum(i => i.Quantity) / config.BuyTriggerValue),
            BuyXTriggerType.MinimumPurchaseAmount =>
                (int)Math.Floor(buyItems.Sum(i => i.LineTotal) / config.BuyTriggerValue),
            _ => 0
        };

        if (discount.PerOrderUsageLimit.HasValue)
        {
            rawTriggers = Math.Min(rawTriggers, Math.Max(0, discount.PerOrderUsageLimit.Value));
        }

        if (rawTriggers <= 0)
        {
            return result;
        }

        // Step 5 & 6: Determine optimal triggers and available get items, accounting for overlap
        List<DiscountContextLineItem> availableGetItems;
        int maxDiscountableQuantity;

        if (!hasOverlap)
        {
            availableGetItems = getItems.ToList();
            maxDiscountableQuantity = rawTriggers * config.GetQuantity;
        }
        else
        {
            var resolved = ResolveOverlappingGetItems(
                buyItems,
                getItems,
                buyItemIds,
                getItemIds,
                config,
                rawTriggers);

            if (resolved.AvailableGetItems.Count == 0 || resolved.MaxDiscountableQuantity <= 0)
            {
                return result; // All get items were required for buy qualification
            }

            availableGetItems = resolved.AvailableGetItems;
            maxDiscountableQuantity = resolved.MaxDiscountableQuantity;
        }

        // Step 7: Sort items by selection method and apply discount
        var sortedGetItems = SortBySelectionMethod(availableGetItems, config.SelectionMethod);
        var discountedItems = ApplyDiscount(
            sortedGetItems,
            maxDiscountableQuantity,
            discount,
            config,
            context);

        result.DiscountedLineItems = discountedItems;
        result.ProductDiscountAmount = discountedItems.Sum(i => i.TotalDiscount);
        result.TotalDiscountAmount = result.ProductDiscountAmount;

        return result;
    }

    private static (List<DiscountContextLineItem> AvailableGetItems, int MaxDiscountableQuantity) ResolveOverlappingGetItems(
        List<DiscountContextLineItem> buyItems,
        List<DiscountContextLineItem> getItems,
        HashSet<Guid> buyItemIds,
        HashSet<Guid> getItemIds,
        DiscountBuyXGetYConfig config,
        int maxTriggers)
    {
        var nonOverlappingBuyItems = buyItems.Where(b => !getItemIds.Contains(b.LineItemId)).ToList();
        var nonOverlappingGetItems = getItems.Where(g => !buyItemIds.Contains(g.LineItemId)).ToList();
        var overlappingItems = getItems.Where(g => buyItemIds.Contains(g.LineItemId)).ToList();

        // Sort overlapping items in buy-consumption order:
        // Consume zero-price items first for quantity triggers (useless for Get),
        // then consume opposite of selection preference so best Get items remain available.
        var sortedOverlapping = config.SelectionMethod == BuyXGetYSelectionMethod.Cheapest
            ? overlappingItems
                .OrderBy(i => i.UnitPrice <= 0 ? 0 : 1)
                .ThenByDescending(i => i.UnitPrice)
                .ToList()
            : overlappingItems
                .OrderBy(i => i.UnitPrice <= 0 ? 0 : 1)
                .ThenBy(i => i.UnitPrice)
                .ToList();

        var bestEffectiveGetQty = 0;
        var bestMaxDiscountableQty = 0;
        List<DiscountContextLineItem> bestAvailable = [];

        // Search trigger counts 1..maxTriggers to find the deal count that maximizes discountable get items
        // (properly handles GetQuantity > 1, partial deals, and MinimumPurchaseAmount spend reservation).
        for (var triggers = 1; triggers <= maxTriggers; triggers++)
        {
            var available = ReserveBuyItemsAndCollectGetItems(
                nonOverlappingBuyItems,
                nonOverlappingGetItems,
                sortedOverlapping,
                config,
                triggers);

            if (available == null)
            {
                break;
            }

            var discountableQty = available.Where(i => i.UnitPrice > 0).Sum(i => i.Quantity);
            if (discountableQty == 0)
            {
                // More triggers only consume more buy items and can never increase remaining get items
                break;
            }

            var triggerCap = triggers * config.GetQuantity;
            var effectiveGetQty = Math.Min(triggerCap, discountableQty);

            if (effectiveGetQty > bestEffectiveGetQty)
            {
                bestEffectiveGetQty = effectiveGetQty;
                bestMaxDiscountableQty = triggerCap;
                bestAvailable = available;
            }
        }

        return (bestAvailable, bestMaxDiscountableQty);
    }

    private static List<DiscountContextLineItem>? ReserveBuyItemsAndCollectGetItems(
        List<DiscountContextLineItem> nonOverlappingBuyItems,
        List<DiscountContextLineItem> nonOverlappingGetItems,
        List<DiscountContextLineItem> sortedOverlapping,
        DiscountBuyXGetYConfig config,
        int triggers)
    {
        List<DiscountContextLineItem> adjustedGetItems = [.. nonOverlappingGetItems];

        if (config.BuyTriggerType == BuyXTriggerType.MinimumQuantity)
        {
            var buyQtyNeeded = (int)Math.Ceiling(triggers * config.BuyTriggerValue);
            var nonOverlapBuyQty = nonOverlappingBuyItems.Sum(i => i.Quantity);
            var remainingBuyQty = Math.Max(0, buyQtyNeeded - nonOverlapBuyQty);

            foreach (var item in sortedOverlapping)
            {
                if (remainingBuyQty <= 0)
                {
                    adjustedGetItems.Add(item);
                    continue;
                }

                var quantityUsedForBuy = Math.Min(item.Quantity, remainingBuyQty);
                remainingBuyQty -= quantityUsedForBuy;

                var remainingQuantity = item.Quantity - quantityUsedForBuy;
                if (remainingQuantity > 0)
                {
                    adjustedGetItems.Add(CloneWithQuantity(item, remainingQuantity));
                }
            }

            return remainingBuyQty > 0 ? null : adjustedGetItems;
        }

        if (config.BuyTriggerType == BuyXTriggerType.MinimumPurchaseAmount)
        {
            var buyAmountNeeded = triggers * config.BuyTriggerValue;
            var nonOverlapBuyAmount = nonOverlappingBuyItems.Sum(i => i.LineTotal);
            var remainingBuyAmount = Math.Max(0m, buyAmountNeeded - nonOverlapBuyAmount);

            foreach (var item in sortedOverlapping)
            {
                if (remainingBuyAmount <= 0m)
                {
                    adjustedGetItems.Add(item);
                    continue;
                }

                if (item.UnitPrice <= 0m)
                {
                    // Zero-priced items contribute $0 toward spend requirement
                    adjustedGetItems.Add(item);
                    continue;
                }

                var unitsNeeded = (int)Math.Ceiling(remainingBuyAmount / item.UnitPrice);
                var quantityUsedForBuy = Math.Min(item.Quantity, unitsNeeded);
                remainingBuyAmount = Math.Max(0m, remainingBuyAmount - (quantityUsedForBuy * item.UnitPrice));

                var remainingQuantity = item.Quantity - quantityUsedForBuy;
                if (remainingQuantity > 0)
                {
                    adjustedGetItems.Add(CloneWithQuantity(item, remainingQuantity));
                }
            }

            return remainingBuyAmount > 0m ? null : adjustedGetItems;
        }

        return null;
    }

    private static DiscountContextLineItem CloneWithQuantity(DiscountContextLineItem item, int remainingQuantity) =>
        new()
        {
            LineItemId = item.LineItemId,
            ProductId = item.ProductId,
            ProductRootId = item.ProductRootId,
            CollectionIds = item.CollectionIds,
            ProductFilterIds = item.ProductFilterIds,
            ProductTypeId = item.ProductTypeId,
            SupplierId = item.SupplierId,
            WarehouseId = item.WarehouseId,
            Sku = item.Sku,
            Quantity = remainingQuantity,
            UnitPrice = item.UnitPrice,
            LineTotal = remainingQuantity * item.UnitPrice,
            IsTaxable = item.IsTaxable,
            TaxRate = item.TaxRate,
            IsAddon = item.IsAddon,
            ParentLineItemId = item.ParentLineItemId
        };

    private static List<DiscountTargetRule> CreateTargetRulesFromConfig(
        DiscountTargetType targetType,
        List<Guid> targetIds,
        List<DiscountTargetRule> exclusionRules)
    {
        List<DiscountTargetRule> rules = [];
        if (targetType != DiscountTargetType.AllProducts)
        {
            rules.Add(new DiscountTargetRule
            {
                TargetType = targetType,
                TargetIds = System.Text.Json.JsonSerializer.Serialize(targetIds),
                IsExclusion = false
            });
        }

        if (exclusionRules.Count > 0)
        {
            rules.AddRange(exclusionRules);
        }

        return rules;
    }

    private static List<DiscountContextLineItem> SortBySelectionMethod(
        List<DiscountContextLineItem> items,
        BuyXGetYSelectionMethod method)
    {
        return method switch
        {
            BuyXGetYSelectionMethod.Cheapest => items.OrderBy(i => i.UnitPrice).ToList(),
            BuyXGetYSelectionMethod.MostExpensive => items.OrderByDescending(i => i.UnitPrice).ToList(),
            _ => items
        };
    }

    private List<DiscountedLineItem> ApplyDiscount(
        List<DiscountContextLineItem> sortedItems,
        int maxDiscountableQuantity,
        Discount discount,
        DiscountBuyXGetYConfig config,
        DiscountContext context)
    {
        var currencyCode = context.CurrencyCode;
        var resolvedFixedAmount = ResolveFixedRewardAmount(discount, config, context);
        List<DiscountedLineItem> discountedItems = [];
        var remainingQuantityToDiscount = maxDiscountableQuantity;

        foreach (var item in sortedItems)
        {
            if (remainingQuantityToDiscount <= 0)
            {
                break;
            }

            // Skip zero-priced items (no benefit to discount)
            if (item.UnitPrice <= 0)
            {
                continue;
            }

            var quantityToDiscount = Math.Min(item.Quantity, remainingQuantityToDiscount);
            remainingQuantityToDiscount -= quantityToDiscount;

            decimal discountPerUnit;
            decimal totalDiscount;
            if (discount.ApplyAfterTax)
            {
                var skipTaxAdjustment = context.PricesIncludeTax || context.IsTaxExempt;
                var taxMultiplier = !skipTaxAdjustment && item.IsTaxable && item.TaxRate > 0
                    ? 1m + (item.TaxRate / 100m)
                    : 1m;
                var unitPriceIncludingTax = skipTaxAdjustment
                    ? item.UnitPrice
                    : currencyService.Round(item.UnitPrice * taxMultiplier, currencyCode);

                var discountPerUnitIncludingTax = config.GetValueType switch
                {
                    DiscountValueType.Percentage =>
                        currencyService.Round(unitPriceIncludingTax * (config.GetValue / 100m), currencyCode),
                    DiscountValueType.FixedAmount =>
                        Math.Min(resolvedFixedAmount, unitPriceIncludingTax),
                    _ => unitPriceIncludingTax
                };

                var totalDiscountIncludingTax = discountPerUnitIncludingTax * quantityToDiscount;
                var lineCap = currencyService.Round(item.UnitPrice * quantityToDiscount, currencyCode);
                totalDiscount = skipTaxAdjustment
                    ? Math.Clamp(currencyService.Round(totalDiscountIncludingTax, currencyCode), 0m, lineCap)
                    : Math.Clamp(
                        currencyService.Round(totalDiscountIncludingTax / taxMultiplier, currencyCode),
                        0m,
                        lineCap);
                discountPerUnit = quantityToDiscount > 0
                    ? Math.Clamp(currencyService.Round(totalDiscount / quantityToDiscount, currencyCode), 0m, item.UnitPrice)
                    : 0m;
            }
            else if (config.GetValueType == DiscountValueType.Percentage)
            {
                discountPerUnit = Math.Clamp(
                    currencyService.Round(item.UnitPrice * (config.GetValue / 100m), currencyCode),
                    0m,
                    item.UnitPrice);
                totalDiscount = currencyService.Round(discountPerUnit * quantityToDiscount, currencyCode);
            }
            else if (config.GetValueType == DiscountValueType.FixedAmount)
            {
                // Fixed amount cannot exceed item price
                discountPerUnit = Math.Clamp(resolvedFixedAmount, 0m, item.UnitPrice);
                totalDiscount = currencyService.Round(discountPerUnit * quantityToDiscount, currencyCode);
            }
            else // Free
            {
                discountPerUnit = item.UnitPrice;
                totalDiscount = currencyService.Round(discountPerUnit * quantityToDiscount, currencyCode);
            }

            discountedItems.Add(new DiscountedLineItem
            {
                LineItemId = item.LineItemId,
                ProductId = item.ProductId,
                DiscountedQuantity = quantityToDiscount,
                DiscountPerUnit = discountPerUnit,
                TotalDiscount = totalDiscount,
                OriginalUnitPrice = item.UnitPrice,
                DiscountedUnitPrice = Math.Max(0m, item.UnitPrice - discountPerUnit)
            });
        }

        return discountedItems;
    }

    private decimal ResolveFixedRewardAmount(Discount discount, DiscountBuyXGetYConfig config, DiscountContext context)
    {
        if (config.GetValueType != DiscountValueType.FixedAmount)
        {
            return config.GetValue;
        }

        var currencyValues = discount.CurrencyValues;
        if (currencyValues.Count > 0)
        {
            if (!string.IsNullOrWhiteSpace(context.PresentmentCurrencyCode))
            {
                var presentmentMatch = currencyValues.FirstOrDefault(kvp =>
                    string.Equals(kvp.Key, context.PresentmentCurrencyCode, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(presentmentMatch.Key))
                {
                    var isDifferentCurrency = !string.IsNullOrWhiteSpace(context.CurrencyCode) &&
                        !string.Equals(context.PresentmentCurrencyCode, context.CurrencyCode, StringComparison.OrdinalIgnoreCase);

                    if (!isDifferentCurrency)
                    {
                        return presentmentMatch.Value;
                    }

                    if (context.PresentmentToStoreRate is > 0m)
                    {
                        return currencyService.Round(
                            presentmentMatch.Value * context.PresentmentToStoreRate.Value,
                            context.CurrencyCode);
                    }

                    // Fail closed on missing/invalid FX rate: skip CurrencyValues[presentmentCurrency]
                    // and fall back to store-currency values below.
                }
            }

            if (!string.IsNullOrWhiteSpace(context.CurrencyCode))
            {
                var storeMatch = currencyValues.FirstOrDefault(kvp =>
                    string.Equals(kvp.Key, context.CurrencyCode, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(storeMatch.Key))
                {
                    return storeMatch.Value;
                }
            }
        }

        return config.GetValue;
    }
}
