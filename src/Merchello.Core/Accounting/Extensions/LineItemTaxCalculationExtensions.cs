using System.Globalization;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services;

namespace Merchello.Core.Accounting.Extensions;

/// <summary>
/// Shared discount classification and discounted taxable line-item helpers used by
/// LineItemService, CheckoutService, InvoiceService, and InvoiceEditService.
/// </summary>
public static class LineItemTaxCalculationExtensions
{
    /// <summary>
    /// ExtendedData key persisted on FreeShipping discount line items when per-group shipping taxability
    /// (<c>RatesIncludeTax</c>) is known, recording the exact portion of the shipping discount applied to
    /// taxable (<c>RatesIncludeTax == false</c>) shipping groups.
    /// </summary>
    public const string TaxableShippingDiscountAmountExtendedDataKey = "TaxableShippingDiscountAmount";

    /// <summary>
    /// Returns true when a discount line item represents a FreeShipping discount
    /// (reduces shipping cost and shipping tax rather than product subtotal/product tax).
    /// </summary>
    public static bool IsShippingDiscount(this LineItem discount)
    {
        if (discount.LineItemType != LineItemType.Discount)
        {
            return false;
        }

        if (!discount.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountCategory, out var categoryObj))
        {
            return false;
        }

        var category = categoryObj.UnwrapJsonElement()?.ToString();
        return string.Equals(category, nameof(DiscountCategory.FreeShipping), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true when a discount line item represents a PaymentFeeReward discount
    /// (waives or reduces payment method fee and its tax rather than product subtotal/product tax).
    /// </summary>
    public static bool IsPaymentFeeDiscount(this LineItem discount)
    {
        if (discount.LineItemType != LineItemType.Discount)
        {
            return false;
        }

        if (!discount.ExtendedData.TryGetValue("DiscountRewardType", out var rewardTypeObj))
        {
            return false;
        }

        var rewardType = rewardTypeObj.UnwrapJsonElement()?.ToString();
        return string.Equals(rewardType, nameof(DiscountRewardType.PaymentFee), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true when a promotional discount line item has already had its pre-tax
    /// monetary value calculated by DiscountEngine and stored as a FixedAmount.
    /// Prevents LineItemService from reverse-calculating ApplyAfterTax a second time.
    /// </summary>
    public static bool IsPreConvertedPromotionalAfterTaxDiscount(this LineItem discount)
    {
        if (discount.LineItemType != LineItemType.Discount)
        {
            return false;
        }

        if (!discount.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.DiscountId) ||
            !discount.ExtendedData.ContainsKey("PromotionalDiscountValueType"))
        {
            return false;
        }

        if (!discount.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountValueType, out var typeObj))
        {
            return false;
        }

        var valueType = typeObj.UnwrapJsonElement()?.ToString();
        return string.Equals(valueType, nameof(DiscountValueType.FixedAmount), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true when a discount line item represents a non-tax-reducing credit
    /// (e.g., an <c>IPriceAdjuster</c> with <c>Amount &lt; 0 &amp;&amp; !IsTaxable</c>)
    /// that reduces Discount/AdjustedSubTotal/Total without altering tax calculation (S03-04).
    /// </summary>
    public static bool IsNonTaxReducingDiscount(this LineItem discount)
    {
        if (discount.LineItemType != LineItemType.Discount ||
            !discount.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsNonTaxReducingDiscount, out var raw))
        {
            return false;
        }

        var unwrapped = raw.UnwrapJsonElement();
        return unwrapped switch
        {
            bool b => b,
            string s when bool.TryParse(s, out var parsed) => parsed,
            _ => false
        };
    }

    /// <summary>
    /// Returns true when a discount line item needs after-tax reverse calculation during line-item calculation.
    /// </summary>
    public static bool NeedsAfterTaxReverseCalculation(this LineItem discount)
    {
        if (discount.LineItemType != LineItemType.Discount ||
            discount.IsShippingDiscount() ||
            discount.IsPaymentFeeDiscount() ||
            discount.IsNonTaxReducingDiscount() ||
            discount.IsPreConvertedPromotionalAfterTaxDiscount())
        {
            return false;
        }

        if (!discount.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.ApplyAfterTax, out var applyAfterTaxObj))
        {
            return false;
        }

        var unwrapped = applyAfterTaxObj.UnwrapJsonElement();
        return unwrapped switch
        {
            bool b => b,
            string s when bool.TryParse(s, out var parsed) => parsed,
            _ => false
        };
    }

    /// <summary>
    /// Calculates the applied shipping discount capped at the gross shipping amount.
    /// </summary>
    public static decimal CalculateShippingDiscountApplied(
        IEnumerable<LineItem> lineItems,
        decimal shippingAmount,
        ICurrencyService currencyService,
        string currencyCode)
    {
        if (shippingAmount <= 0m)
        {
            return 0m;
        }

        var rawShippingDiscount = lineItems
            .Where(IsShippingDiscount)
            .Sum(d => Math.Abs(d.Amount));

        if (rawShippingDiscount <= 0m)
        {
            return 0m;
        }

        return currencyService.Round(Math.Min(rawShippingDiscount, shippingAmount), currencyCode);
    }

    /// <summary>
    /// Calculates the net taxable shipping amount after any FreeShipping discount is applied,
    /// preserving the taxable/non-taxable split when some carriers have RatesIncludeTax = true.
    /// When shipping discount line items carry <see cref="TaxableShippingDiscountAmountExtendedDataKey"/>,
    /// that exact taxable discount amount is subtracted directly; otherwise pro-rata fallback applies.
    /// </summary>
    public static decimal CalculateNetTaxableShipping(
        IEnumerable<LineItem> lineItems,
        decimal shippingTotal,
        decimal taxableShippingTotal,
        ICurrencyService currencyService,
        string currencyCode)
    {
        var clampedTotal = Math.Max(0m, shippingTotal);
        var clampedTaxable = Math.Clamp(taxableShippingTotal, 0m, clampedTotal);
        if (clampedTaxable <= 0m)
        {
            return 0m;
        }

        var shippingDiscounts = lineItems.Where(IsShippingDiscount).ToList();
        var rawShippingDiscount = shippingDiscounts.Sum(d => Math.Abs(d.Amount));
        if (rawShippingDiscount <= 0m)
        {
            return clampedTaxable;
        }

        var shippingDiscountApplied = currencyService.Round(Math.Min(rawShippingDiscount, clampedTotal), currencyCode);
        if (shippingDiscountApplied <= 0m)
        {
            return clampedTaxable;
        }

        var netShipping = Math.Max(0m, clampedTotal - shippingDiscountApplied);
        if (netShipping <= 0m)
        {
            return 0m;
        }

        var hasExplicitTaxableDiscount = false;
        var explicitTaxableDiscount = 0m;
        var explicitTotalDiscount = 0m;
        foreach (var discount in shippingDiscounts)
        {
            var discountAbs = Math.Abs(discount.Amount);
            if (discountAbs <= 0m)
            {
                continue;
            }

            if (TryGetTaxableShippingDiscountAmount(discount, out var explicitTaxable))
            {
                hasExplicitTaxableDiscount = true;
                explicitTaxableDiscount += Math.Clamp(explicitTaxable, 0m, discountAbs);
                explicitTotalDiscount += discountAbs;
            }
        }

        if (hasExplicitTaxableDiscount)
        {
            var effectiveExplicitTotal = explicitTotalDiscount;
            var effectiveExplicitTaxable = explicitTaxableDiscount;
            if (effectiveExplicitTotal > shippingDiscountApplied && effectiveExplicitTotal > 0m)
            {
                effectiveExplicitTaxable = explicitTaxableDiscount * (shippingDiscountApplied / effectiveExplicitTotal);
                effectiveExplicitTotal = shippingDiscountApplied;
            }

            var remainingTaxable = Math.Max(0m, clampedTaxable - effectiveExplicitTaxable);
            var untaggedDiscount = Math.Max(0m, shippingDiscountApplied - effectiveExplicitTotal);
            var remainingTotal = Math.Max(0m, clampedTotal - effectiveExplicitTotal);
            if (untaggedDiscount > 0m && remainingTotal > 0m && remainingTaxable > 0m)
            {
                var remainingNet = Math.Max(0m, remainingTotal - untaggedDiscount);
                remainingTaxable = remainingTaxable * (remainingNet / remainingTotal);
            }

            return currencyService.Round(
                Math.Clamp(remainingTaxable, 0m, Math.Min(clampedTaxable, netShipping)),
                currencyCode);
        }

        return currencyService.Round(clampedTaxable * (netShipping / clampedTotal), currencyCode);
    }

    private static bool TryGetTaxableShippingDiscountAmount(LineItem discount, out decimal amount)
    {
        amount = 0m;
        if (!discount.ExtendedData.TryGetValue(TaxableShippingDiscountAmountExtendedDataKey, out var raw))
        {
            return false;
        }

        var unwrapped = raw.UnwrapJsonElement();
        if (unwrapped is decimal dec)
        {
            amount = dec;
            return true;
        }

        if (unwrapped is double dbl)
        {
            amount = (decimal)dbl;
            return true;
        }

        if (unwrapped is int i)
        {
            amount = i;
            return true;
        }

        if (unwrapped is long l)
        {
            amount = l;
            return true;
        }

        return decimal.TryParse(unwrapped?.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out amount);
    }

    /// <summary>
    /// Builds TaxableLineItem records for external tax providers (e.g., Avalara, Stripe Tax, TaxJar),
    /// applying linked and pro-rated unlinked product/order discounts so external providers
    /// calculate tax on net discounted amounts rather than full gross prices.
    /// Payment fees are excluded because payment fee tax and PaymentFeeReward discounts are calculated separately.
    /// </summary>
    public static List<TaxableLineItem> BuildDiscountedTaxableLineItems(
        IEnumerable<LineItem> lineItems,
        ICurrencyService currencyService,
        string currencyCode,
        bool pricesIncludeTax = false) =>
        BuildDiscountedTaxableLineItems(lineItems, currencyService, currencyCode, pricesIncludeTax, OrderRoundingMode.Default);

    /// <summary>
    /// The same, for a store that rounds tax as <paramref name="roundingMode"/> says. Pass the mode the totals use, so
    /// both share discounts out alike when some prices include tax and others do not.
    /// </summary>
    public static List<TaxableLineItem> BuildDiscountedTaxableLineItems(
        IEnumerable<LineItem> lineItems,
        ICurrencyService currencyService,
        string currencyCode,
        bool pricesIncludeTax,
        OrderRoundingMode roundingMode)
    {
        var allItems = lineItems.ToList();
        var productItems = allItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();

        if (productItems.Count == 0)
        {
            return [];
        }

        var lineTotalsById = BuildDiscountedLineTotalsCore(
            allItems,
            productItems,
            currencyService,
            currencyCode,
            pricesIncludeTax,
            reconcileUnlinkedRemainder: false,
            roundingMode);

        var results = new List<TaxableLineItem>(productItems.Count);
        foreach (var li in productItems)
        {
            var netLineTotal = lineTotalsById[li.Id];
            var unitAmount = li.Quantity > 0
                ? netLineTotal / li.Quantity
                : li.Amount;
            results.Add(MapTaxableLineItem(li, unitAmount, li.GetPricesIncludeTax(pricesIncludeTax)));
        }

        return results;
    }

    /// <summary>
    /// Computes exact per-line post-discount totals for return eligibility and refund ceilings,
    /// absorbing any minor-unit rounding remainder from unlinked order-level discounts onto the
    /// final eligible line so the sum across all lines never exceeds the paid merchandise total.
    /// </summary>
    internal static Dictionary<Guid, decimal> BuildReconciledDiscountedLineTotals(
        IEnumerable<LineItem> lineItems,
        ICurrencyService currencyService,
        string currencyCode,
        bool pricesIncludeTax = false)
    {
        var allItems = lineItems.ToList();
        var productItems = allItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();

        if (productItems.Count == 0)
        {
            return [];
        }

        return BuildDiscountedLineTotalsCore(
            allItems,
            productItems,
            currencyService,
            currencyCode,
            pricesIncludeTax,
            reconcileUnlinkedRemainder: true,
            OrderRoundingMode.Default);
    }

    private static Dictionary<Guid, decimal> BuildDiscountedLineTotalsCore(
        List<LineItem> allItems,
        List<LineItem> productItems,
        ICurrencyService currencyService,
        string currencyCode,
        bool pricesIncludeTax,
        bool reconcileUnlinkedRemainder,
        OrderRoundingMode roundingMode)
    {
        if (productItems.HasMixedTaxBasis(pricesIncludeTax))
        {
            var mixedLines = MixedTaxBasisLines.Create(allItems, pricesIncludeTax, currencyService, currencyCode, roundingMode);
            return productItems.ToDictionary(li => li.Id, mixedLines.GetDiscountedTotal);
        }

        var discountItems = allItems
            .Where(li => li.LineItemType == LineItemType.Discount &&
                         !li.IsShippingDiscount() &&
                         !li.IsPaymentFeeDiscount() &&
                         !li.IsNonTaxReducingDiscount())
            .ToList();

        if (discountItems.Count == 0)
        {
            return productItems.ToDictionary(
                li => li.Id,
                li => Math.Max(0m, currencyService.Round(li.Amount * li.Quantity, currencyCode)));
        }

        var subTotal = productItems.Sum(li => currencyService.Round(li.Amount * li.Quantity, currencyCode));
        var beforeTaxDiscounts = discountItems.Where(d => !d.NeedsAfterTaxReverseCalculation()).ToList();
        var afterTaxDiscounts = discountItems.Where(d => d.NeedsAfterTaxReverseCalculation()).ToList();

        // 1. Linked before-tax discounts reduce their matched product line item directly (capped at line total)
        var linkedDiscountByLineId = new Dictionary<Guid, decimal>();
        foreach (var discount in beforeTaxDiscounts.Where(d => !string.IsNullOrEmpty(d.DependantLineItemSku) || d.GetParentLineItemId().HasValue))
        {
            var linkedItem = FindLinkedItem(discount, productItems);
            if (linkedItem == null)
            {
                continue;
            }

            var linkedTotal = currencyService.Round(linkedItem.Amount * linkedItem.Quantity, currencyCode);
            var discountAbs = Math.Abs(ResolveDiscountAmount(discount, linkedTotal, currencyService, currencyCode));
            var currentLinked = linkedDiscountByLineId.GetValueOrDefault(linkedItem.Id);
            linkedDiscountByLineId[linkedItem.Id] = Math.Min(Math.Max(0m, linkedTotal), currentLinked + discountAbs);
        }

        // 2. Unlinked before-tax order discounts pro-rate across remaining post-linked amounts
        var unlinkedDiscountAbs = beforeTaxDiscounts
            .Where(d => string.IsNullOrEmpty(d.DependantLineItemSku) && !d.GetParentLineItemId().HasValue)
            .Sum(d => Math.Abs(ResolveDiscountAmount(d, subTotal, currencyService, currencyCode)));

        // 3. Manual after-tax discounts (reverse-calculated using current line item tax rates)
        var manualAfterTaxByLineId = new Dictionary<Guid, decimal>();
        if (afterTaxDiscounts.Count > 0)
        {
            var taxableItems = productItems.Where(li => li.IsTaxable).ToList();
            var beforeTaxTotalSigned = -(linkedDiscountByLineId.Values.Sum() + unlinkedDiscountAbs);

            foreach (var discount in afterTaxDiscounts)
            {
                var afterTaxAmount = ResolveAfterTaxDiscountAmount(
                    discount, productItems, taxableItems, subTotal, beforeTaxTotalSigned, currencyService, currencyCode, pricesIncludeTax);
                if (afterTaxAmount <= 0m)
                {
                    continue;
                }

                List<LineItem> applicable = !string.IsNullOrEmpty(discount.DependantLineItemSku) || discount.GetParentLineItemId().HasValue
                    ? FindLinkedItem(discount, productItems) is { IsTaxable: true } li ? [li] : []
                    : taxableItems;

                var withAfterTax = applicable.Select(li => new
                {
                    Item = li,
                    TaxRate = li.TaxRate / 100m,
                    AfterTax = pricesIncludeTax
                        ? currencyService.Round(li.Amount * li.Quantity, currencyCode)
                        : currencyService.Round(li.Amount * li.Quantity * (1m + (li.TaxRate / 100m)), currencyCode)
                }).ToList();

                var totalAfterTax = withAfterTax.Sum(x => x.AfterTax);
                if (totalAfterTax <= 0m)
                {
                    continue;
                }

                foreach (var entry in withAfterTax)
                {
                    var proportion = entry.AfterTax / totalAfterTax;
                    var itemAfterTax = currencyService.Round(afterTaxAmount * proportion, currencyCode);
                    var itemReduction = pricesIncludeTax
                        ? itemAfterTax
                        : currencyService.Round(itemAfterTax / (1m + entry.TaxRate), currencyCode);
                    manualAfterTaxByLineId[entry.Item.Id] = manualAfterTaxByLineId.GetValueOrDefault(entry.Item.Id) + itemReduction;
                }
            }
        }

        var remainingByLineId = productItems.ToDictionary(
            li => li.Id,
            li => Math.Max(0m, currencyService.Round(li.Amount * li.Quantity, currencyCode) - linkedDiscountByLineId.GetValueOrDefault(li.Id)));

        // Pro-rate unlinked order discounts across ALL remaining product/custom/addon items
        // (taxable and non-taxable) so discounts do not shift 100% onto taxable lines.
        var totalAllRemaining = remainingByLineId.Values.Sum();
        var orderDiscount = OrderDiscountShares.Create(
            unlinkedDiscountAbs, productItems.Select(li => (li.IsPriceAdjustmentCharge(), remainingByLineId[li.Id])));
        var remainingUnlinkedToAllocate = Math.Min(unlinkedDiscountAbs, totalAllRemaining);
        var lastPositiveIdx = -1;
        if (reconcileUnlinkedRemainder)
        {
            for (var idx = productItems.Count - 1; idx >= 0; idx--)
            {
                if (remainingByLineId[productItems[idx].Id] > 0m && orderDiscount.For(productItems[idx].IsPriceAdjustmentCharge(), 1m) > 0m)
                {
                    lastPositiveIdx = idx;
                    break;
                }
            }
        }

        var totals = new Dictionary<Guid, decimal>(productItems.Count);
        for (var idx = 0; idx < productItems.Count; idx++)
        {
            var li = productItems[idx];
            var remaining = remainingByLineId[li.Id];
            var netLineTotal = remaining;

            if (unlinkedDiscountAbs > 0m && totalAllRemaining > 0m && remaining > 0m)
            {
                decimal proRated;
                if (reconcileUnlinkedRemainder)
                {
                    proRated = idx == lastPositiveIdx
                        ? Math.Min(remaining, remainingUnlinkedToAllocate)
                        : Math.Min(remaining, currencyService.Round(orderDiscount.For(li.IsPriceAdjustmentCharge(), remaining), currencyCode));
                    remainingUnlinkedToAllocate = Math.Max(0m, currencyService.Round(remainingUnlinkedToAllocate - proRated, currencyCode));
                }
                else
                {
                    proRated = currencyService.Round(orderDiscount.For(li.IsPriceAdjustmentCharge(), remaining), currencyCode);
                }

                netLineTotal -= proRated;
            }

            if (manualAfterTaxByLineId.TryGetValue(li.Id, out var afterTaxPreTaxDiscount))
            {
                netLineTotal -= afterTaxPreTaxDiscount;
            }

            totals[li.Id] = currencyService.Round(Math.Max(0m, netLineTotal), currencyCode);
        }

        return totals;
    }

    private static TaxableLineItem MapTaxableLineItem(LineItem li, decimal unitAmount, bool pricesIncludeTax)
    {
        var taxGroupId = li.TaxGroupId.HasValue && li.TaxGroupId.Value != Guid.Empty
            ? li.TaxGroupId
            : null;

        return new TaxableLineItem
        {
            LineItemId = li.Id,
            Sku = string.IsNullOrWhiteSpace(li.Sku) ? li.Id.ToString("N") : li.Sku!,
            Name = li.Name ?? li.Sku ?? li.Id.ToString("N"),
            Amount = unitAmount,
            Quantity = li.Quantity,
            TaxGroupId = taxGroupId,
            IsTaxable = li.IsTaxable,
            PricesIncludeTax = pricesIncludeTax
        };
    }

    internal static decimal ResolveDiscountAmount(
        LineItem discount,
        decimal baseAmount,
        ICurrencyService currencyService,
        string currencyCode)
    {
        var (discountType, discountValue) = ExtractDiscountData(discount);
        if (discountType == nameof(DiscountValueType.Percentage))
        {
            return -currencyService.Round(baseAmount * (discountValue / 100m), currencyCode);
        }

        if (discountType == nameof(DiscountValueType.Free))
        {
            return -baseAmount;
        }

        return discount.Amount;
    }

    private static decimal ResolveAfterTaxDiscountAmount(
        LineItem discount,
        List<LineItem> productItems,
        List<LineItem> taxableItems,
        decimal subTotal,
        decimal beforeTaxDiscountTotal,
        ICurrencyService currencyService,
        string currencyCode,
        bool pricesIncludeTax)
    {
        var (discountType, discountValue) = ExtractDiscountData(discount);
        if (discountType == nameof(DiscountValueType.FixedAmount))
        {
            return Math.Abs(discount.Amount);
        }

        if (discountType == nameof(DiscountValueType.Percentage))
        {
            if (!string.IsNullOrEmpty(discount.DependantLineItemSku) || discount.GetParentLineItemId().HasValue)
            {
                var linked = FindLinkedItem(discount, productItems);
                if (linked != null)
                {
                    var multiplier = !pricesIncludeTax && linked.IsTaxable ? 1m + (linked.TaxRate / 100m) : 1m;
                    var linkedAfterTax = currencyService.Round(
                        linked.Amount * linked.Quantity * multiplier,
                        currencyCode);
                    return currencyService.Round(linkedAfterTax * (discountValue / 100m), currencyCode);
                }
            }
            else
            {
                var remainingRatio = subTotal > 0m ? Math.Max(0m, (subTotal + beforeTaxDiscountTotal) / subTotal) : 0m;
                var totalAfterTax = productItems.Sum(li =>
                {
                    var multiplier = !pricesIncludeTax && li.IsTaxable ? 1m + (li.TaxRate / 100m) : 1m;
                    var itemAfterTax = li.Amount * li.Quantity * multiplier;
                    return currencyService.Round(itemAfterTax * remainingRatio, currencyCode);
                });
                return currencyService.Round(totalAfterTax * (discountValue / 100m), currencyCode);
            }
        }

        return Math.Abs(discount.Amount);
    }

    private static (string DiscountType, decimal DiscountValue) ExtractDiscountData(LineItem discount)
    {
        var discountType = nameof(DiscountValueType.FixedAmount);
        var discountValue = Math.Abs(discount.Amount);

        if (discount.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountValueType, out var typeObj))
        {
            discountType = typeObj.UnwrapJsonElement()?.ToString() ?? discountType;
        }

        if (discount.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountValue, out var valueObj))
        {
            var unwrapped = valueObj.UnwrapJsonElement();
            if (unwrapped is decimal dec)
            {
                discountValue = dec;
            }
            else if (decimal.TryParse(unwrapped?.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
            {
                discountValue = parsed;
            }
        }

        return (discountType, discountValue);
    }

    internal static LineItem? FindLinkedItem(LineItem discount, List<LineItem> productItems)
    {
        var parentLineItemId = discount.GetParentLineItemId();
        if (parentLineItemId.HasValue)
        {
            // ParentLineItemId is authoritative; do not fall back to another line with the same SKU.
            return productItems.FirstOrDefault(p => p.Id == parentLineItemId.Value);
        }

        if (discount.OrderId.HasValue)
        {
            var byOrderAndSku = productItems.FirstOrDefault(p =>
                p.OrderId == discount.OrderId &&
                string.Equals(p.Sku, discount.DependantLineItemSku, StringComparison.OrdinalIgnoreCase));
            if (byOrderAndSku != null)
            {
                return byOrderAndSku;
            }
        }

        return productItems.FirstOrDefault(p =>
            string.Equals(p.Sku, discount.DependantLineItemSku, StringComparison.OrdinalIgnoreCase));
    }
}
