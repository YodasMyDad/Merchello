using Merchello.Core.Accounting.Models;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Works out what a basket with both kinds of price costs, by hand. Nothing here calls Merchello's own calculation, so
/// a test that compares with it fails when that calculation is wrong everywhere in the same way.
/// </summary>
internal sealed class ExpectedMixedBasket(int decimals)
{
    private readonly List<(Guid Id, decimal Amount, bool IncludesTax, decimal TaxRate)> _lines = [];

    public decimal SubTotal { get; private set; }

    public decimal Total { get; private set; }

    /// <summary>Not rounded: each line of the real calculation may round its own tax.</summary>
    public decimal Tax { get; private set; }

    /// <summary>
    /// False when an order discount only comes off prices that tax is added to. Such a price cannot take every value, so
    /// the total can miss by one smallest unit.
    /// </summary>
    public bool CanReachTotal { get; private set; }

    /// <summary>One smallest unit of the currency for each line.</summary>
    public decimal TaxTolerance => _lines.Count * (1m / (decimal)Math.Pow(10, decimals));

    public ExpectedMixedBasket Add(Guid id, decimal price, int quantity, bool includesTax, decimal taxRate)
    {
        _lines.Add((id, Round(price * quantity), includesTax, taxRate));
        return this;
    }

    public ExpectedMixedBasket Add(LineItem line, bool includesTax) =>
        Add(line.Id, line.Amount, line.Quantity, includesTax, line.IsTaxable ? line.TaxRate : 0m);

    /// <param name="linkedTo">The line that has its own discount.</param>
    /// <param name="linkedDiscount">How much that line's discount is worth, in the line's own terms.</param>
    /// <param name="orderPercentage">Percentage off the whole order, before other discounts.</param>
    /// <param name="orderAmount">Amount off the price with tax of the whole order.</param>
    /// <param name="isTaxableOnly">The order discount is only taken off lines that have tax.</param>
    public ExpectedMixedBasket Calculate(
        Guid? linkedTo = null,
        Func<decimal, decimal>? linkedDiscount = null,
        decimal orderPercentage = 0m,
        decimal orderAmount = 0m,
        bool isTaxableOnly = false)
    {
        SubTotal = _lines.Sum(WithTax);
        var charged = _lines
            .Select(l => l.Id == linkedTo ? l with { Amount = l.Amount - Math.Min(l.Amount, Round(linkedDiscount!(l.Amount))) } : l)
            .ToList();
        var afterLinked = charged.Sum(WithTax);
        var discounted = charged.Where(l => !isTaxableOnly || l.TaxRate > 0m).ToList();
        var discountable = discounted.Sum(WithTax);
        var percentageOf = isTaxableOnly ? discountable : SubTotal;
        CanReachTotal = discounted.Any(l => l.Amount > 0m && (l.IncludesTax || l.TaxRate == 0m));
        var orderDiscount = Math.Min(discountable, orderAmount + Round(percentageOf * orderPercentage / 100m));
        Total = afterLinked - orderDiscount;

        var share = discountable > 0m ? orderDiscount / discountable : 0m;
        Tax = charged.Where(l => l.TaxRate > 0m).Sum(l =>
        {
            var paid = WithTax(l) * (1m - share);
            return paid - (paid / (1m + (l.TaxRate / 100m)));
        });
        return this;
    }

    private decimal WithTax((Guid Id, decimal Amount, bool IncludesTax, decimal TaxRate) line) =>
        line.IncludesTax ? line.Amount : line.Amount + Round(line.Amount * line.TaxRate / 100m);

    private decimal Round(decimal amount) => Math.Round(amount, decimals, MidpointRounding.AwayFromZero);
}
