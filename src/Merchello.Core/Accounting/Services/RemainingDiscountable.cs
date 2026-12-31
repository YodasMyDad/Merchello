using Merchello.Core.Discounts.Models;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// What is left to discount, in the store currency, while discounts are worked out one after another.
/// </summary>
internal sealed class RemainingDiscountable
{
    private RemainingDiscountable(Dictionary<Guid, decimal> lines, decimal subTotal, decimal shipping)
    {
        Lines = lines;
        SubTotal = subTotal;
        Shipping = shipping;
    }

    public Dictionary<Guid, decimal> Lines { get; }

    public decimal SubTotal { get; set; }

    public decimal Shipping { get; set; }

    public static RemainingDiscountable From(DiscountContext context) => new(
        context.LineItems.ToDictionary(li => li.LineItemId, li => Math.Max(0m, li.LineTotal)),
        Math.Max(0m, context.SubTotal),
        Math.Max(0m, context.ShippingTotal));

    public RemainingDiscountable Copy() => new(new Dictionary<Guid, decimal>(Lines), SubTotal, Shipping);

    public void DeductFromLine(Guid lineItemId, decimal amount)
    {
        var remaining = Lines.GetValueOrDefault(lineItemId);
        var deducted = Math.Min(amount, remaining);
        Lines[lineItemId] = remaining - deducted;
        DeductFromOrder(deducted);
    }

    public void DeductFromOrder(decimal amount) => SubTotal = Math.Max(0m, SubTotal - amount);
}
