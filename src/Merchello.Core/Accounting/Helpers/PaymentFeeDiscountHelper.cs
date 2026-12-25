using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Accounting.Helpers;

/// <summary>
/// The payment fee before and after a discount on it. An invoice stores the fee without that discount, while its fee line
/// holds the whole fee and its <c>Discount</c> includes what was taken off.
/// </summary>
internal static class PaymentFeeDiscountHelper
{
    /// <summary>
    /// What was taken off the fee, for totals that follow from the lines.
    /// </summary>
    public static decimal GetTakenOff(IReadOnlyCollection<LineItem> lineItems, decimal discount)
    {
        var onLines = SumDiscounts(lineItems);
        var fee = SumFees(lineItems);
        return Math.Min(onLines, fee > 0m ? fee : discount);
    }

    /// <summary>
    /// What was taken off the fee of a saved invoice.
    /// </summary>
    public static decimal GetTakenOff(Invoice invoice, IReadOnlyCollection<LineItem> lineItems, decimal shipping)
    {
        var takenOff = GetTakenOff(lineItems, invoice.Discount);
        if (invoice.PaymentFee is > 0m || takenOff >= SumFees(lineItems))
        {
            return takenOff;
        }

        // Up to 2.14.2 every edit took the discount off again. The last time there was less of the fee left than that.
        // With tax in the prices the adjusted subtotal can lack that tax, so the discount lines are used there.
        var productDiscounts = invoice.PricesIncludeTax
            ? lineItems
                .Where(li => li.LineItemType == LineItemType.Discount && !li.IsPaymentFeeDiscount() && !li.IsShippingDiscount())
                .Sum(li => Math.Abs(li.Amount * li.Quantity))
            : Math.Max(0m, invoice.SubTotal - invoice.AdjustedSubTotal);
        var otherDiscounts = productDiscounts +
            InvoiceTaxShippingHelper.ResolveNonProductDiscount(WithoutFeeDiscounts(lineItems), invoice.Discount, shipping);
        return Math.Clamp(invoice.Discount - otherDiscounts, 0m, takenOff);
    }

    /// <summary>
    /// The stored fee with its discount added back, so that a calculation that takes the discount off gives the stored fee.
    /// </summary>
    public static decimal? GetStoredFeeBeforeDiscount(Invoice invoice, IReadOnlyCollection<LineItem> lineItems, decimal shipping)
    {
        decimal? stored = invoice.PaymentFee is > 0m ? invoice.PaymentFee : null;
        return SumDiscounts(lineItems) > 0m && (stored.HasValue || SumFees(lineItems) > 0m)
            ? (stored ?? 0m) + GetTakenOff(invoice, lineItems, shipping)
            : stored;
    }

    /// <summary>
    /// The fee to calculate with when an invoice is edited: the whole fee, so that its discount is taken off once.
    /// </summary>
    public static decimal? GetFeeForEdit(Invoice invoice, IReadOnlyCollection<LineItem> lineItems)
    {
        var discount = SumDiscounts(lineItems);
        if (discount > 0m && SumFees(lineItems) is > 0m and var fee)
        {
            return fee;
        }

        return invoice.PaymentFee is > 0m ? invoice.PaymentFee.Value + discount : null;
    }

    public static decimal SumFees(IEnumerable<LineItem> lineItems) =>
        lineItems
            .Where(li => li.LineItemType == LineItemType.PaymentFee)
            .Sum(li => Math.Max(0m, li.Amount * Math.Max(1, li.Quantity)));

    public static IEnumerable<LineItem> WithoutFeeDiscounts(IEnumerable<LineItem> lineItems) =>
        lineItems.Where(li => !li.IsPaymentFeeDiscount());

    private static decimal SumDiscounts(IEnumerable<LineItem> lineItems) =>
        lineItems.Where(li => li.IsPaymentFeeDiscount()).Sum(li => Math.Abs(li.Amount));
}
