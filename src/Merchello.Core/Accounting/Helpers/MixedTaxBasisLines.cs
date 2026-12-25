using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.Accounting.Helpers;

/// <summary>
/// Spreads discounts over lines when some prices include tax and others do not. Basket totals, invoice totals, tax
/// provider payloads and refund limits all read their line amounts from here, so they cannot disagree.
/// Order discounts are shared out by what each line costs with tax, then taken off in the line's own terms. The price
/// with tax falls by exactly the discount: one line takes the rounding remainder.
/// </summary>
internal sealed class MixedTaxBasisLines
{
    private readonly ICurrencyService _currencyService;
    private readonly string _currencyCode;
    private readonly bool _defaultPricesIncludeTax;
    private readonly Dictionary<Guid, decimal> _discountedByLineId;

    private MixedTaxBasisLines(
        List<LineItem> lines,
        Dictionary<Guid, decimal> discountedByLineId,
        ICurrencyService currencyService,
        string currencyCode,
        bool defaultPricesIncludeTax)
    {
        Lines = lines;
        _discountedByLineId = discountedByLineId;
        _currencyService = currencyService;
        _currencyCode = currencyCode;
        _defaultPricesIncludeTax = defaultPricesIncludeTax;
    }

    /// <summary>All sellable lines.</summary>
    public List<LineItem> Lines { get; }

    /// <summary>The line's total after every discount, in the line's own terms.</summary>
    public decimal GetDiscountedTotal(LineItem line) => _discountedByLineId[line.Id];

    /// <summary>The line's total before discounts, in the line's own terms.</summary>
    public decimal GetTotal(LineItem line) =>
        Math.Max(0m, _currencyService.Round(line.Amount * line.Quantity, _currencyCode));

    public bool IncludesTax(LineItem line) => line.GetPricesIncludeTax(_defaultPricesIncludeTax);

    /// <summary>
    /// Adds up what lines cost with tax. Tax on lines priced without it is rounded as <paramref name="roundingMode"/> says.
    /// </summary>
    /// <param name="amountOf">The amount of each line, in its own terms.</param>
    /// <param name="roundingMode">How the store rounds tax.</param>
    /// <param name="taxByLineId">Tax a tax provider returned for each line, used instead of our own rate.</param>
    public decimal SumWithTax(
        Func<LineItem, decimal> amountOf,
        OrderRoundingMode roundingMode,
        IReadOnlyDictionary<Guid, decimal>? taxByLineId = null) =>
        SumWithTax(Lines, amountOf, _defaultPricesIncludeTax, roundingMode, _currencyService, _currencyCode, taxByLineId);

    private static decimal SumWithTax(
        List<LineItem> lines,
        Func<LineItem, decimal> amountOf,
        bool defaultPricesIncludeTax,
        OrderRoundingMode roundingMode,
        ICurrencyService currencyService,
        string currencyCode,
        IReadOnlyDictionary<Guid, decimal>? taxByLineId = null)
    {
        var total = 0m;
        var tax = 0m;
        foreach (var line in lines)
        {
            var amount = amountOf(line);
            total += amount;
            if (!HasAddedTax(line, defaultPricesIncludeTax))
            {
                continue;
            }

            tax += taxByLineId != null && taxByLineId.TryGetValue(line.Id, out var providerTax)
                ? providerTax
                : CalculateAddedTax(amount, Math.Max(1, line.Quantity), line.TaxRate, roundingMode, currencyService, currencyCode);
        }

        return currencyService.Round(total + currencyService.Round(tax, currencyCode), currencyCode);
    }

    private static bool HasAddedTax(LineItem line, bool defaultPricesIncludeTax) =>
        !line.GetPricesIncludeTax(defaultPricesIncludeTax) && GetTaxRate(line) > 0m;

    /// <summary>
    /// Tax to add to an amount that does not include it. Not rounded when the store rounds tax once per order.
    /// </summary>
    public static decimal CalculateAddedTax(
        decimal amount,
        int quantity,
        decimal taxRate,
        OrderRoundingMode roundingMode,
        ICurrencyService currencyService,
        string currencyCode)
    {
        if (amount <= 0m || taxRate <= 0m)
        {
            return 0m;
        }

        return roundingMode switch
        {
            OrderRoundingMode.Unit when quantity > 1 => currencyService.Round(
                currencyService.Round((amount / quantity) * (taxRate / 100m), currencyCode) * quantity,
                currencyCode),
            OrderRoundingMode.Total => amount * (taxRate / 100m),
            _ => currencyService.Round(amount * (taxRate / 100m), currencyCode)
        };
    }

    public static MixedTaxBasisLines Create(
        IReadOnlyCollection<LineItem> lineItems,
        bool defaultPricesIncludeTax,
        ICurrencyService currencyService,
        string currencyCode,
        OrderRoundingMode roundingMode)
    {
        var lines = lineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.GiftCard)
            .ToList();
        var discounts = lineItems
            .Where(li => li.LineItemType == LineItemType.Discount && !li.IsShippingDiscount() && !li.IsPaymentFeeDiscount())
            .ToList();

        var totals = lines.ToDictionary(li => li.Id, li => Math.Max(0m, Round(li.Amount * li.Quantity)));
        var remaining = new Dictionary<Guid, decimal>(totals);
        var subTotal = PriceWithTax(li => totals[li.Id]);
        var beforeTaxDiscounts = discounts.Where(d => !d.IsNonTaxReducingDiscount() && !d.NeedsAfterTaxReverseCalculation()).ToList();

        // 1. Discounts tied to a line are in that line's own terms.
        foreach (var discount in beforeTaxDiscounts.Where(IsLinked))
        {
            if (LineItemTaxCalculationExtensions.FindLinkedItem(discount, lines) is { } line)
            {
                var amount = Math.Abs(LineItemTaxCalculationExtensions.ResolveDiscountAmount(discount, totals[line.Id], currencyService, currencyCode));
                remaining[line.Id] -= Math.Min(amount, remaining[line.Id]);
            }
        }

        // 2. Order discounts include tax.
        var orderDiscount = beforeTaxDiscounts
            .Where(d => !IsLinked(d))
            .Sum(d => Math.Abs(LineItemTaxCalculationExtensions.ResolveDiscountAmount(d, subTotal, currencyService, currencyCode)));
        var goods = lines.Where(li => !li.IsPriceAdjustmentCharge()).ToList();
        var onGoods = Math.Min(Round(orderDiscount), goods.Sum(li => WithTax(li, remaining[li.Id])));
        Spread(onGoods, goods);
        Spread(Round(orderDiscount) - onGoods, lines.Where(li => li.IsPriceAdjustmentCharge()).ToList());

        // 3. Discounts on the price with tax.
        var taxableLines = lines.Where(li => li.LineItemType != LineItemType.GiftCard && li.IsTaxable).ToList();
        var afterEarlierDiscounts = taxableLines.Sum(li => WithTax(li, remaining[li.Id]));
        foreach (var discount in discounts.Where(d => d.NeedsAfterTaxReverseCalculation()))
        {
            if (!IsLinked(discount))
            {
                Spread(Math.Abs(LineItemTaxCalculationExtensions.ResolveDiscountAmount(discount, afterEarlierDiscounts, currencyService, currencyCode)), taxableLines);
            }
            else if (LineItemTaxCalculationExtensions.FindLinkedItem(discount, lines) is { IsTaxable: true } line)
            {
                Spread(Math.Abs(LineItemTaxCalculationExtensions.ResolveDiscountAmount(discount, WithTax(line, totals[line.Id]), currencyService, currencyCode)), [line]);
            }
        }

        return new MixedTaxBasisLines(
            lines,
            remaining,
            currencyService,
            currencyCode,
            defaultPricesIncludeTax);

        decimal Round(decimal amount) => currencyService.Round(amount, currencyCode);

        decimal PriceWithTax(Func<LineItem, decimal> amountOf) =>
            SumWithTax(lines, amountOf, defaultPricesIncludeTax, roundingMode, currencyService, currencyCode);

        decimal WithTax(LineItem line, decimal amount) =>
            line.GetPricesIncludeTax(defaultPricesIncludeTax)
                ? amount
                : Round(amount + CalculateAddedTax(amount, 1, GetTaxRate(line), OrderRoundingMode.Total, currencyService, currencyCode));

        decimal WithoutAddedTax(LineItem line, decimal amount) =>
            line.GetPricesIncludeTax(defaultPricesIncludeTax) ? amount : Round(amount / (1m + (GetTaxRate(line) / 100m)));

        void Spread(decimal discountWithTax, List<LineItem> targets)
        {
            // The largest line comes last. The order does not depend on how the lines were stored.
            var weights = targets.ToDictionary(li => li.Id, li => WithTax(li, remaining[li.Id]));
            var open = targets
                .Where(li => remaining[li.Id] > 0m)
                .OrderBy(li => weights[li.Id])
                .ThenBy(li => li.Sku, StringComparer.Ordinal)
                .ThenBy(li => li.Quantity)
                .ToList();
            var totalWeight = weights.Values.Sum();
            var left = Math.Min(Round(discountWithTax), totalWeight);
            if (left <= 0m)
            {
                return;
            }

            var isFullyDiscounted = left == totalWeight;
            var toSpread = left;
            var priceAfterDiscount = PriceWithTax(li => remaining[li.Id]) - left;
            for (var i = 0; i < open.Count; i++)
            {
                var line = open[i];
                if (isFullyDiscounted)
                {
                    remaining[line.Id] = 0m;
                    continue;
                }

                var share = i == open.Count - 1
                    ? left
                    : Math.Min(left, Round(toSpread * (weights[line.Id] / totalWeight)));
                left -= share;
                remaining[line.Id] = Math.Max(0m, remaining[line.Id] - WithoutAddedTax(line, share));
            }

            if (!isFullyDiscounted)
            {
                TakeRemainder(open, priceAfterDiscount);
            }
        }

        // Taking tax out of the shares and adding it again can move the price by a few minor units. The remainder goes
        // to the largest line that can take it. When only lines with added tax are left, one minor unit can be out of reach.
        void TakeRemainder(List<LineItem> discountedLines, decimal expectedPrice)
        {
            var largestFirst = discountedLines.AsEnumerable().Reverse().ToList();
            var withAddedTax = largestFirst.Where(li => HasAddedTax(li, defaultPricesIncludeTax)).ToList();
            if (TakeOnOneLine(expectedPrice))
            {
                return;
            }

            // A line with added tax can only reach some prices: move it a little and let another line take the rest.
            foreach (var line in withAddedTax)
            {
                if (TryNearbyAmounts(line, () => TakeOnOneLine(expectedPrice)))
                {
                    return;
                }
            }

            bool TakeOnOneLine(decimal price)
            {
                var remainder = PriceWithTax(li => remaining[li.Id]) - price;
                if (remainder == 0m)
                {
                    return true;
                }

                // Without added tax, the price moves with the line one for one.
                foreach (var line in largestFirst.Where(li => !HasAddedTax(li, defaultPricesIncludeTax)))
                {
                    var amount = remaining[line.Id] - remainder;
                    if (amount >= 0m && amount <= totals[line.Id])
                    {
                        remaining[line.Id] = amount;
                        return true;
                    }
                }

                return withAddedTax.Any(line => TryNearbyAmounts(line, () => PriceWithTax(li => remaining[li.Id]) == price));
            }
        }

        bool TryNearbyAmounts(LineItem line, Func<bool> isSettled)
        {
            var original = remaining[line.Id];
            var minorUnit = currencyService.FromMinorUnits(1, currencyCode);
            foreach (var step in new[] { 1, -1, 2, -2, 3, -3 })
            {
                var amount = original + (step * minorUnit);
                if (amount < 0m || amount > totals[line.Id])
                {
                    continue;
                }

                remaining[line.Id] = amount;
                if (isSettled())
                {
                    return true;
                }
            }

            remaining[line.Id] = original;
            return false;
        }
    }

    private static bool IsLinked(LineItem discount) =>
        !string.IsNullOrEmpty(discount.DependantLineItemSku) || discount.GetParentLineItemId().HasValue;

    private static decimal GetTaxRate(LineItem line) =>
        line.IsTaxable && line.LineItemType != LineItemType.GiftCard ? Math.Max(0m, line.TaxRate) : 0m;
}
