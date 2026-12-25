using Merchello.Core.Tax.Services.Models;

namespace Merchello.Core.Tax.Services;

/// <summary>
/// Shares the discounts on a whole order out over its items by what each costs. A charge the shop adds, such as handling,
/// only takes what is left when the goods are free.
/// </summary>
internal sealed class OrderDiscountShares
{
    private readonly decimal _goods;
    private readonly decimal _surcharges;
    private readonly decimal _discountOnGoods;
    private readonly decimal _discountOnSurcharges;

    private OrderDiscountShares(decimal discount, decimal goods, decimal surcharges)
    {
        _goods = goods;
        _surcharges = surcharges;
        _discountOnGoods = Math.Min(discount, goods);
        _discountOnSurcharges = Math.Min(discount - _discountOnGoods, surcharges);
    }

    /// <summary>
    /// Works out the shares.
    /// </summary>
    /// <param name="discount">The discount, not negative.</param>
    /// <param name="items">What each item costs after its own discounts.</param>
    public static OrderDiscountShares Create(decimal discount, IEnumerable<(bool IsSurcharge, decimal Amount)> items)
    {
        var amounts = items.ToLookup(x => x.IsSurcharge, x => x.Amount);
        return new OrderDiscountShares(discount, amounts[false].Sum(), amounts[true].Sum());
    }

    public static OrderDiscountShares Create(OrderTaxInput input, Func<TaxableItemWithDiscounts, decimal> amountOf) =>
        Create(Math.Max(0m, -input.UnlinkedBeforeTaxDiscountTotal), input.TaxableItems.Select(i => (i.IsSurcharge, amountOf(i))));

    public decimal For(TaxableItemWithDiscounts item, decimal amount) => For(item.IsSurcharge, amount);

    /// <summary>
    /// The part of the discount for an item that costs <paramref name="amount"/>. Not rounded.
    /// </summary>
    public decimal For(bool isSurcharge, decimal amount)
    {
        var (discount, total) = isSurcharge ? (_discountOnSurcharges, _surcharges) : (_discountOnGoods, _goods);
        return total > 0m ? discount * (amount / total) : 0m;
    }
}
