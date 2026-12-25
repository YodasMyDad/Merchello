using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Accounting.Helpers;

/// <summary>
/// The line prices, subtotal and discounts to show for an invoice or basket, so that the lines add up to the subtotal and
/// the subtotal less the discount to what was charged for the goods. They differ from the stored prices when:
/// <list type="bullet">
/// <item>some prices include tax and others do not: every line is shown with tax;</item>
/// <item>the buyer is exempt from the tax in the prices: every line is shown without tax;</item>
/// <item>the tax in the prices was exchanged for the tax of the destination: every line is shown with that tax.</item>
/// </list>
/// All other invoices are shown exactly as they are stored. Nothing here changes what is stored or charged.
/// </summary>
internal sealed class ShownLinePrices
{
    // The number of decimals of a currency does not depend on any setting.
    private static readonly CurrencyService DefaultCurrencies = new(Options.Create(new MerchelloSettings()));

    private readonly List<LineItem> _lines;
    private readonly Dictionary<Guid, decimal> _factors = [];
    private readonly Dictionary<Guid, decimal> _lineTotals = [];
    private readonly Dictionary<Guid, decimal> _discountTotals = [];
    private readonly IReadOnlyDictionary<Guid, decimal>? _homeTaxRates;
    private readonly bool _containerPricesIncludeTax;
    private readonly bool _shownPricesIncludeTax;
    private readonly bool _isTaxExempt;
    private readonly bool _isTaxTakenOut;
    private readonly string _currencyCode;
    private readonly ICurrencyService _currencyService;

    private ShownLinePrices(Amounts amounts, string currencyCode, ICurrencyService? currencyService)
    {
        _lines = amounts.LineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.GiftCard)
            .ToList();
        _homeTaxRates = amounts.HomeTaxRates;
        _containerPricesIncludeTax = amounts.PricesIncludeTax;
        _isTaxExempt = amounts.IsTaxExempt;
        _currencyCode = currencyCode;
        _currencyService = currencyService ?? DefaultCurrencies;
        SubTotal = amounts.SubTotal;
        Discount = amounts.Discount;
        IsMixed = _lines.HasMixedTaxBasis(_containerPricesIncludeTax);

        var fees = amounts.LineItems.Where(li => li.LineItemType == LineItemType.PaymentFee).ToList();
        var feeTotal = PaymentFeeDiscountHelper.SumFees(fees);
        PaymentFeeDiscount = Round(amounts.PaymentFeeDiscount);
        PaymentFeeTaxRate = feeTotal <= 0m
            ? null
            : _isTaxExempt
                ? 0m
                : fees.Where(li => li.IsTaxable).Sum(li => Math.Max(0m, li.Amount * Math.Max(1, li.Quantity)) * li.TaxRate) / feeTotal;

        var nonProductDiscount = PaymentFeeDiscount + InvoiceTaxShippingHelper.ResolveNonProductDiscount(
            PaymentFeeDiscountHelper.WithoutFeeDiscounts(amounts.LineItems), amounts.Discount - PaymentFeeDiscount, amounts.Shipping);
        var productDiscount = Math.Max(0m, amounts.Discount - nonProductDiscount);
        var taxAddedLater = amounts.AdjustedSubTotal - (amounts.SubTotal - productDiscount);
        _isTaxTakenOut = _containerPricesIncludeTax &&
            (_isTaxExempt ? taxAddedLater < 0m : taxAddedLater != 0m && amounts.CanHaveDestinationTax);
        IsRestated = IsMixed || _isTaxTakenOut;
        _shownPricesIncludeTax = _containerPricesIncludeTax && !(_isTaxExempt && IsRestated);
        if (!IsRestated)
        {
            return;
        }

        foreach (var line in _lines)
        {
            _factors[line.Id] = CalculateFactor(line);
        }

        SetLineTotals(isRoundedPerUnit: false);
        var discounts = new ProductDiscounts(this, amounts.LineItems, productDiscount);

        // One order of several was loaded: its lines cannot be compared with the totals of the invoice.
        var inInvoiceTerms = _lines.Sum(ToContainerTotal);
        if (Math.Abs(inInvoiceTerms - amounts.SubTotal) > GetRoundingRoom())
        {
            if (_isTaxTakenOut)
            {
                (SubTotal, Discount) = InvoiceTaxShippingHelper.ReconcileTaxExemptGrossSubTotalAndDiscount(
                    amounts.SubTotal, amounts.Discount, amounts.AdjustedSubTotal, nonProductDiscount, _currencyCode, _currencyService);
            }

            discounts.ConvertEach(productDiscount > 0m ? (Discount - nonProductDiscount) / productDiscount : 1m);
            return;
        }

        if (!_isTaxTakenOut)
        {
            if (Math.Abs(SubTotal - _lineTotals.Values.Sum()) <= GetRoundingRoom())
            {
                MatchSubTotal(SubTotal);
            }

            discounts.Share(productDiscount);
            return;
        }

        FitUnknownRates(discounts, amounts.AdjustedSubTotal);
        SetLineTotals(isRoundedPerUnit: false);
        var expectedDiscount = discounts.GetShownTotal();
        if (Math.Abs(_lineTotals.Values.Sum() - expectedDiscount - amounts.AdjustedSubTotal) > GetRoundingRoom())
        {
            // The totals do not follow from the lines, for example on an imported invoice: show what is stored.
            IsRestated = IsMixed;
            _isTaxTakenOut = false;
            _shownPricesIncludeTax = _containerPricesIncludeTax;
            _factors.Clear();
            _lineTotals.Clear();
            foreach (var line in IsMixed ? _lines : [])
            {
                _factors[line.Id] = CalculateFactor(line);
            }

            return;
        }

        if (productDiscount == 0m)
        {
            SubTotal = amounts.AdjustedSubTotal;
            MatchSubTotal(SubTotal);
            return;
        }

        // The store can round tax per unit or per line. Follow whichever leaves the discount closest to its real value.
        var perLine = _lineTotals.Values.Sum() - amounts.AdjustedSubTotal;
        SetLineTotals(isRoundedPerUnit: true);
        var perUnit = _lineTotals.Values.Sum() - amounts.AdjustedSubTotal;
        if (Math.Abs(perLine - expectedDiscount) <= Math.Abs(perUnit - expectedDiscount))
        {
            SetLineTotals(isRoundedPerUnit: false);
        }

        var minorUnit = _currencyService.FromMinorUnits(1, _currencyCode);
        var shownDiscount = _lineTotals.Values.Sum() - amounts.AdjustedSubTotal;
        if (shownDiscount < minorUnit)
        {
            // Rounding can be larger than a small discount. Never let it hide the discount.
            shownDiscount = Math.Max(minorUnit, Round(expectedDiscount));
            AddToLargestLine(amounts.AdjustedSubTotal + shownDiscount - _lineTotals.Values.Sum());
        }

        SubTotal = amounts.AdjustedSubTotal + shownDiscount;
        Discount = shownDiscount + nonProductDiscount;
        discounts.Share(shownDiscount);
    }

    /// <summary>
    /// True when the invoice holds prices with and without tax.
    /// </summary>
    public bool IsMixed { get; }

    /// <summary>
    /// True when the prices shown can differ from the stored ones. When false, everything is shown as it is stored.
    /// </summary>
    public bool IsRestated { get; }

    /// <summary>
    /// True when webhooks and shopping agents need the prices shown beside the stored ones: the invoice holds prices with
    /// and without tax, or lines whose home tax was replaced by the destination's.
    /// </summary>
    public bool NeedsDisplayPrices => IsMixed || (!_isTaxExempt && _lines.Any(li => li.GetReplacedHomeTaxRate().HasValue));

    public decimal SubTotal { get; }

    public string CurrencyCode => _currencyCode;

    /// <summary>
    /// What was taken off the payment fee. It is part of the discount, and the stored fee is already without it.
    /// </summary>
    public decimal PaymentFeeDiscount { get; }

    /// <summary>
    /// The tax rate of the payment fee, or null when the fee has no line.
    /// </summary>
    public decimal? PaymentFeeTaxRate { get; }

    public decimal Discount { get; }

    /// <param name="invoice">The invoice, with its orders and their lines.</param>
    /// <param name="currencyService">Used for rounding. Null rounds with the default settings.</param>
    /// <param name="defaultCurrencyCode">The currency when the invoice does not name one.</param>
    /// <param name="knownLines">The lines at hand when the invoice was loaded without its orders.</param>
    public static ShownLinePrices For(
        Invoice invoice,
        ICurrencyService? currencyService,
        string? defaultCurrencyCode = null,
        IEnumerable<LineItem>? knownLines = null)
    {
        var shipping = (invoice.Orders ?? []).Sum(o => o.ShippingCost);
        var homeTaxRates = InvoiceHomeTaxRates.Read(invoice);
        var lineItems = (invoice.Orders is { Count: > 0 } ? invoice.Orders.SelectMany(o => o.LineItems ?? []) : knownLines ?? []).ToList();
        return new ShownLinePrices(
            new Amounts(
                lineItems,
                invoice.PricesIncludeTax,
                InvoiceTaxShippingHelper.IsInvoiceTaxExempt(invoice),
                invoice.SubTotal,
                invoice.Discount,
                invoice.AdjustedSubTotal,
                shipping,
                homeTaxRates,
                homeTaxRates != null || IsTaxInAdjustedSubTotal(invoice, shipping),
                PaymentFeeDiscountHelper.GetTakenOff(invoice, lineItems, shipping)),
            string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? defaultCurrencyCode ?? string.Empty : invoice.CurrencyCode,
            currencyService);
    }

    /// <summary>
    /// The same for totals that were calculated but not saved yet, such as the preview of an edit.
    /// </summary>
    /// <param name="homeTaxRates">The home tax rates that were taken out of the prices, or null when none were.</param>
    /// <param name="paymentFeeDiscount">What was taken off the payment fee. Null follows the lines.</param>
    public static ShownLinePrices For(
        IReadOnlyCollection<LineItem> lineItems,
        bool pricesIncludeTax,
        bool isTaxExempt,
        decimal subTotal,
        decimal discount,
        decimal adjustedSubTotal,
        decimal shipping,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRates,
        string currencyCode,
        ICurrencyService currencyService,
        decimal? paymentFeeDiscount = null) =>
        new(
            new Amounts(
                lineItems,
                pricesIncludeTax,
                isTaxExempt,
                subTotal,
                discount,
                adjustedSubTotal,
                shipping,
                homeTaxRates,
                homeTaxRates != null || lineItems.Any(li => li.GetReplacedHomeTaxRate().HasValue),
                paymentFeeDiscount ?? PaymentFeeDiscountHelper.GetTakenOff(lineItems, discount)),
            currencyCode,
            currencyService);

    /// <summary>
    /// The same for a basket, in the store's currency.
    /// </summary>
    public static ShownLinePrices For(
        Basket basket,
        bool pricesIncludeTax,
        bool isTaxExempt,
        string currencyCode,
        ICurrencyService currencyService) =>
        For(
            basket.LineItems,
            pricesIncludeTax,
            isTaxExempt,
            basket.SubTotal,
            basket.Discount,
            basket.AdjustedSubTotal - Math.Max(0m, basket.AppliedPriceAdjustments.Where(a => !a.IsPostTax).Sum(a => a.Amount)),
            basket.Shipping,
            homeTaxRates: null,
            currencyCode,
            currencyService);

    /// <summary>
    /// The price of one unit.
    /// </summary>
    public decimal UnitPrice(LineItem line) => Convert(line, line.Amount);

    /// <summary>
    /// Another amount in the terms of the line's price, such as its price before a sale, in the terms shown.
    /// </summary>
    public decimal Convert(LineItem line, decimal amount)
    {
        var factor = GetFactor(line);
        return factor == 1m ? amount : Round(amount * factor);
    }

    /// <summary>
    /// The price of the whole line. Also takes a line of a shipment, which can hold part of the quantity.
    /// </summary>
    public decimal LineTotal(LineItem line) =>
        _lineTotals.TryGetValue(line.Id, out var total) && _lines.Any(li => li.Id == line.Id && li.Quantity == line.Quantity)
            ? total
            : Convert(line, line.Amount * line.Quantity);

    /// <summary>
    /// The unit amount of any line, also of a discount or a fee, for lists that hold every line of an order.
    /// </summary>
    public decimal UnitAmount(LineItem line) => line.LineItemType switch
    {
        LineItemType.Discount => DiscountAmount(line, line.Amount),
        LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.GiftCard => UnitPrice(line),
        _ => line.Amount
    };

    /// <summary>
    /// The total of any line, also of a discount or a fee, for lists that hold every line of an order.
    /// </summary>
    public decimal TotalAmount(LineItem line) => line.LineItemType switch
    {
        LineItemType.Discount => DiscountAmount(line, line.Amount * line.Quantity),
        LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.GiftCard => LineTotal(line),
        _ => line.Amount * line.Quantity
    };

    /// <summary>
    /// The amount of a discount line. Keeps its sign. The discounts on goods add up to the discount shown.
    /// </summary>
    public decimal DiscountAmount(LineItem discount, decimal amount)
    {
        var stored = discount.Amount * discount.Quantity;
        if (stored == 0m || !_discountTotals.TryGetValue(discount.Id, out var shown))
        {
            return amount;
        }

        return Math.Abs(amount) == Math.Abs(stored)
            ? Math.Sign(amount) * shown
            : Round(shown * (amount / Math.Abs(stored)));
    }

    private decimal Round(decimal amount) => _currencyService.Round(amount, _currencyCode);

    private decimal GetFactor(LineItem line) =>
        !IsRestated ? 1m : _factors.TryGetValue(line.Id, out var factor) ? factor : CalculateFactor(line);

    /// <summary>
    /// What the price of a line is multiplied by to show it.
    /// </summary>
    private decimal CalculateFactor(LineItem line)
    {
        var destinationFactor = LineItemTaxBasisExtensions.GetTaxFactor(line.LineItemType, line.IsTaxable, line.TaxRate);
        if (!line.GetPricesIncludeTax(_containerPricesIncludeTax))
        {
            return _shownPricesIncludeTax ? destinationFactor : 1m;
        }

        var homeFactor = GetHomeTaxRate(line) is { } homeTaxRate
            ? LineItemTaxBasisExtensions.GetTaxFactor(line.LineItemType, line.IsTaxable, homeTaxRate)
            : destinationFactor;
        if (!_shownPricesIncludeTax)
        {
            return 1m / (_isTaxExempt ? homeFactor : destinationFactor);
        }

        // A recorded rate of 0 is known: the tax of the destination was added to the price
        return _isTaxTakenOut && (homeFactor != 1m || line.GetReplacedHomeTaxRate().HasValue) ? destinationFactor / homeFactor : 1m;
    }

    private decimal? GetHomeTaxRate(LineItem line) =>
        line.GetReplacedHomeTaxRate() is { } replaced ? replaced :
        line.TaxGroupId is { } taxGroupId && _homeTaxRates != null && _homeTaxRates.TryGetValue(taxGroupId, out var rate) ? rate : null;

    private decimal ToContainerTotal(LineItem line) =>
        line.ToContainerAmount(Round(line.Amount * line.Quantity), _containerPricesIncludeTax, _currencyService, _currencyCode);

    /// <summary>
    /// How far rounding alone can move the sum of the lines: per unit, per line, or once for each discount.
    /// </summary>
    private decimal GetRoundingRoom() =>
        _currencyService.FromMinorUnits(1, _currencyCode) * (2m + _lines.Sum(li => 1m + (Math.Abs(li.Quantity) / 2m)));

    private void SetLineTotals(bool isRoundedPerUnit)
    {
        foreach (var line in _lines)
        {
            _lineTotals[line.Id] = isRoundedPerUnit && GetFactor(line) != 1m
                ? Convert(line, line.Amount) * line.Quantity
                : Convert(line, line.Amount * line.Quantity);
        }
    }

    /// <summary>
    /// An invoice from an earlier version does not say which home rates were taken out. When the rates on its lines do not
    /// lead to the amount charged, the lines whose rate is not known share the difference.
    /// </summary>
    private void FitUnknownRates(ProductDiscounts discounts, decimal adjustedSubTotal)
    {
        var unknown = _lines
            .Where(li => li.IsTaxable &&
                         li.LineItemType != LineItemType.GiftCard &&
                         li.GetPricesIncludeTax(_containerPricesIncludeTax) &&
                         GetHomeTaxRate(li) == null)
            .ToList();
        if (_isTaxExempt && unknown.Any(li => li.TaxRate <= 0m))
        {
            unknown.RemoveAll(li => li.TaxRate > 0m);
        }

        var paidByLineId = discounts.GetPaidByLineId();
        var gap = adjustedSubTotal - paidByLineId.Values.Sum() + discounts.Credits;
        var paidOnUnknown = unknown.Sum(li => paidByLineId[li.Id]);
        if (Math.Abs(gap) <= GetRoundingRoom() || paidOnUnknown <= 0m)
        {
            return;
        }

        var correction = 1m + (gap / paidOnUnknown);
        if (correction is > 0.5m and < 2m)
        {
            foreach (var line in unknown)
            {
                _factors[line.Id] *= correction;
            }
        }
    }

    /// <summary>
    /// Stores can round tax per unit, per line or once per order. The lines follow whichever the subtotal used.
    /// </summary>
    private void MatchSubTotal(decimal subTotal)
    {
        if (_lineTotals.Values.Sum() == subTotal || _lines.All(li => GetFactor(li) == 1m))
        {
            return;
        }

        SetLineTotals(isRoundedPerUnit: true);
        if (_lineTotals.Values.Sum() == subTotal)
        {
            return;
        }

        SetLineTotals(isRoundedPerUnit: false);
        AddToLargestLine(subTotal - _lineTotals.Values.Sum());
    }

    private void AddToLargestLine(decimal amount)
    {
        var largest = _lines
            .OrderByDescending(li => GetFactor(li) != 1m)
            .ThenByDescending(li => _lineTotals[li.Id])
            .ThenBy(li => li.Sku, StringComparer.Ordinal)
            .First();
        _lineTotals[largest.Id] += amount;
    }

    /// <summary>
    /// False for invoices whose adjusted subtotal was saved without tax, as some imported and older ones are.
    /// </summary>
    private static bool IsTaxInAdjustedSubTotal(Invoice invoice, decimal shipping)
    {
        var expectedTotal = invoice.AdjustedSubTotal + shipping + (invoice.PaymentFee ?? 0m);
        return invoice.AdjustedSubTotal > 0m &&
            (invoice.Tax <= 0m || Math.Abs(expectedTotal - invoice.Total) <= Math.Abs(expectedTotal + invoice.Tax - invoice.Total));
    }

    private sealed record Amounts(
        IReadOnlyCollection<LineItem> LineItems,
        bool PricesIncludeTax,
        bool IsTaxExempt,
        decimal SubTotal,
        decimal Discount,
        decimal AdjustedSubTotal,
        decimal Shipping,
        IReadOnlyDictionary<Guid, decimal>? HomeTaxRates,
        bool CanHaveDestinationTax,
        decimal PaymentFeeDiscount);

    /// <summary>
    /// The discounts on goods, split into those tied to a line, those on the whole order and credits. A credit is taken off
    /// what the buyer pays, so it is shown as it is stored.
    /// </summary>
    private sealed class ProductDiscounts
    {
        private readonly ShownLinePrices _prices;
        private readonly List<(LineItem Discount, LineItem? LinkedLine, decimal Amount)> _discounts;
        private readonly Dictionary<Guid, decimal> _totalByLineId = [];
        private readonly Dictionary<Guid, decimal> _linkedByLineId = [];
        private readonly decimal _orderDiscount;

        public ProductDiscounts(ShownLinePrices prices, IEnumerable<LineItem> lineItems, decimal productDiscount)
        {
            _prices = prices;
            var discounts = lineItems
                .Where(li => li.LineItemType == LineItemType.Discount && !li.IsShippingDiscount() && !li.IsPaymentFeeDiscount())
                .ToList();
            Credits = Math.Min(productDiscount, discounts.Where(d => d.IsNonTaxReducingDiscount()).Sum(d => Math.Abs(d.Amount * d.Quantity)));
            _discounts = discounts
                .Where(d => !d.IsNonTaxReducingDiscount())
                .Select(d =>
                {
                    var linkedLine = !string.IsNullOrEmpty(d.DependantLineItemSku) || d.GetParentLineItemId().HasValue
                        ? LineItemTaxCalculationExtensions.FindLinkedItem(d, prices._lines)
                        : null;
                    return (d, linkedLine, d.ToContainerDiscountAmount(Math.Abs(d.Amount * d.Quantity), linkedLine, prices._containerPricesIncludeTax));
                })
                .ToList();

            var left = productDiscount - Credits;
            foreach (var line in prices._lines)
            {
                _totalByLineId[line.Id] = prices.ToContainerTotal(line);
                _linkedByLineId[line.Id] = Math.Min(
                    Math.Min(left, Math.Max(0m, _totalByLineId[line.Id])),
                    _discounts.Where(d => d.LinkedLine?.Id == line.Id).Sum(d => d.Amount));
                left -= _linkedByLineId[line.Id];
            }

            _orderDiscount = left;
        }

        public decimal Credits { get; }

        /// <summary>
        /// What was charged for each line in the terms shown, before credits. Not rounded.
        /// </summary>
        public Dictionary<Guid, decimal> GetPaidByLineId()
        {
            var afterLinked = _totalByLineId.ToDictionary(total => total.Key, total => total.Value - _linkedByLineId[total.Key]);
            var sum = afterLinked.Values.Sum();
            var orderDiscountRatio = sum > 0m ? _orderDiscount / sum : 0m;
            return _prices._lines.ToDictionary(li => li.Id, li => afterLinked[li.Id] * (1m - orderDiscountRatio) * GetRatio(li));
        }

        /// <summary>
        /// All discounts on goods in the terms shown. Not rounded.
        /// </summary>
        public decimal GetShownTotal() =>
            _prices._lines.Sum(li => _totalByLineId[li.Id] * GetRatio(li)) - GetPaidByLineId().Values.Sum() + Credits;

        /// <summary>
        /// Divides the discount shown over the discount lines, so that they add up to it.
        /// </summary>
        public void Share(decimal shownDiscount)
        {
            var orderRatio = GetOrderRatio();
            var weights = _discounts
                .Select(d => (d.Discount, Amount: d.Amount * (d.LinkedLine == null ? orderRatio : GetRatio(d.LinkedLine))))
                .Where(d => d.Amount > 0m)
                .OrderBy(d => d.Amount)
                .ThenBy(d => d.Discount.Id)
                .ToList();
            var total = weights.Sum(d => d.Amount);
            var left = Math.Max(0m, shownDiscount - Credits);
            for (var i = 0; i < weights.Count; i++)
            {
                var share = i == weights.Count - 1
                    ? left
                    : Math.Min(left, _prices.Round((shownDiscount - Credits) * (weights[i].Amount / total)));
                _prices._discountTotals[weights[i].Discount.Id] = share;
                left -= share;
            }
        }

        /// <summary>
        /// Shows each discount in the terms of its own line, for when the lines at hand are not all lines of the invoice.
        /// </summary>
        /// <param name="orderRatio">The discount shown for the whole invoice against the stored one.</param>
        public void ConvertEach(decimal orderRatio)
        {
            foreach (var (discount, linkedLine, amount) in _discounts)
            {
                _prices._discountTotals[discount.Id] = _prices.Round(amount * (linkedLine == null ? orderRatio : GetRatio(linkedLine)));
            }
        }

        /// <summary>
        /// The amount shown for a line against its amount in the terms of the invoice.
        /// </summary>
        private decimal GetRatio(LineItem line) =>
            _prices.GetFactor(line) / (line.ToContainerAmount(1m, _prices._containerPricesIncludeTax));

        private decimal GetOrderRatio()
        {
            var sum = _totalByLineId.Sum(total => total.Value - _linkedByLineId[total.Key]);
            return sum <= 0m
                ? 1m
                : _prices._lines.Sum(li => (_totalByLineId[li.Id] - _linkedByLineId[li.Id]) * GetRatio(li)) / sum;
        }
    }
}
