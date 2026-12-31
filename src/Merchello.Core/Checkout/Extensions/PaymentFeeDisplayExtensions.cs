using System.Globalization;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;

namespace Merchello.Core.Checkout.Extensions;

/// <summary>
/// The payment method fee as the shopper sees it. Where prices are shown with tax, the fee is too, so that the rows add up
/// to the total; where tax has its own row, the fee is shown without. Nothing here changes what is charged.
/// </summary>
internal static class PaymentFeeDisplayExtensions
{
    /// <summary>
    /// The tax on the fee in store currency. <see cref="Basket.PaymentFeeTax"/> has no column, so for a basket that was
    /// read from the database it comes from the protected data.
    /// </summary>
    public static decimal ResolvePaymentFeeTax(this Basket basket)
    {
        if (basket.PaymentFeeTax > 0m || basket.PaymentFee is not > 0m)
        {
            return basket.PaymentFeeTax;
        }

        if (QuotedBasket.GetTerms(basket) is { Payable: { } payable } quote)
        {
            return payable.PaymentFeeTax * quote.ToStoreRate;
        }

        return basket.GetProtectedExtendedData().TryGetValue(Constants.ExtendedDataKeys.PaymentFeeTax, out var raw) &&
               decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var tax)
            ? tax
            : 0m;
    }

    /// <summary>
    /// What the shop added to or took off the total after tax, in store currency. <see cref="Basket.AppliedPriceAdjustments"/>
    /// has no column, so it comes from the protected data.
    /// </summary>
    public static decimal ResolveAdjustmentsAfterTax(this Basket basket) =>
        ShownPriceAdjustments.Read(basket)?.AmountAdjustments.Sum(a => a.Amount) ?? 0m;

    /// <summary>
    /// The fee for the row in the checkout. A discount on the fee is part of the discount row, so the fee is shown before it.
    /// </summary>
    /// <param name="basket">The basket.</param>
    /// <param name="amounts">The other rows, from <see cref="DisplayCurrencyExtensions.GetDisplayAmounts(Basket?, StorefrontDisplayContext, ICurrencyService)"/>.</param>
    /// <param name="displayContext">The context the rows were made with.</param>
    /// <param name="currencyService">Used for rounding.</param>
    public static decimal GetDisplayPaymentFee(
        this Basket basket,
        DisplayAmounts amounts,
        StorefrontDisplayContext displayContext,
        ICurrencyService currencyService)
    {
        // Shown as the order will have it, like the other rows
        if (OrderCurrencyTotals.ForDisplay(basket, displayContext, currencyService) is { } order)
        {
            return order.Basket.GetDisplayPaymentFee(amounts, order.Context, currencyService);
        }

        var (rate, currency) = (displayContext.ExchangeRate, displayContext.CurrencyCode);
        var fee = basket.PaymentFee ?? 0m;
        var discount = Math.Min(
            basket.LineItems.Where(li => li.LineItemType == LineItemType.Discount && li.IsPaymentFeeDiscount()).Sum(li => Math.Abs(li.Amount)),
            basket.Discount);
        if (fee + discount <= 0m)
        {
            return 0m;
        }

        var tax = basket.ResolvePaymentFeeTax();
        var otherRows = amounts.Shipping +
                        currencyService.Round(basket.AppliedPriceAdjustments.Where(a => a.IsPostTax).Sum(a => a.Amount) * rate, currency);
        if (amounts.DisplayPricesIncTax)
        {
            otherRows += amounts.TaxInclusiveSubTotal - amounts.TaxInclusiveDiscount;
            if (fee > 0m && !basket.GetPricesIncludeTax(displayContext.CatalogPricesIncludeTax))
            {
                discount *= 1m + (tax / fee); // the discount row holds its tax as well
            }
        }
        else
        {
            otherRows += amounts.SubTotal - amounts.Discount + amounts.Tax;
            tax = 0m;
        }

        return CloseRoundingGap(
            currencyService.Round((fee + tax) * rate, currency) + currencyService.Round(discount * rate, currency),
            amounts.Total - otherRows,
            rate,
            currencyService.FromMinorUnits(1, currency));
    }

    /// <summary>
    /// The fee of a payment method the shopper can choose.
    /// </summary>
    /// <param name="fee">The fee without tax, in store currency.</param>
    /// <param name="taxRate">The tax rate to include, or 0.</param>
    /// <param name="displayContext">The shopper's currency.</param>
    /// <param name="currencyService">Used for rounding.</param>
    public static decimal GetDisplayPaymentFee(
        decimal fee,
        decimal taxRate,
        StorefrontDisplayContext displayContext,
        ICurrencyService currencyService)
    {
        var storeCurrency = string.IsNullOrWhiteSpace(displayContext.StoreCurrencyCode) ? displayContext.CurrencyCode : displayContext.StoreCurrencyCode;
        var charged = currencyService.Round(fee, storeCurrency);
        var tax = taxRate > 0m ? currencyService.Round(charged * taxRate / 100m, storeCurrency) : 0m;
        return currencyService.Round((charged + tax) * displayContext.ExchangeRate, displayContext.CurrencyCode);
    }

    /// <summary>
    /// The fee is the last row, so it takes what the rounding of the other rows left over. A larger difference has another
    /// cause and is not hidden in the fee.
    /// </summary>
    public static decimal CloseRoundingGap(decimal fee, decimal remainder, decimal exchangeRate, decimal minorUnit)
    {
        var tolerance = 3m * Math.Max(minorUnit, 0.01m * exchangeRate);
        return remainder > 0m && Math.Abs(remainder - fee) <= tolerance ? remainder : fee;
    }
}
