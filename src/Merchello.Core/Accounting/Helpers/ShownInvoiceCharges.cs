using System.Globalization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Accounting.Helpers;

/// <summary>
/// The delivery and payment fee to show beside <see cref="ShownLinePrices"/>, so that the rows of an invoice add up to its
/// total. Delivery prices can be without tax while the product prices include it, and the other way around. Then:
/// <list type="bullet">
/// <item>an invoice whose tax is shown as "included" shows delivery and the fee with their tax;</item>
/// <item>an invoice with a separate tax row shows delivery without the tax that is already in that row.</item>
/// </list>
/// A payment fee that was discounted is shown before its discount, because the discount row holds that discount.
/// All other invoices are shown exactly as they are stored, also when their rows do not add up: an imported total can leave
/// delivery out, or come from a shop with other tax settings. Nothing here changes what is stored or charged.
/// </summary>
/// <param name="Shipping">The delivery to show.</param>
/// <param name="PaymentFee">The payment fee to show.</param>
internal sealed record ShownInvoiceCharges(decimal Shipping, decimal PaymentFee)
{
    // The number of decimals of a currency does not depend on any setting.
    private static readonly CurrencyService DefaultCurrencies = new(Options.Create(new MerchelloSettings()));

    /// <summary>
    /// What was added to the total after tax, such as an amount rounded up for charity. Below zero when it was taken off.
    /// Only known for a saved invoice.
    /// </summary>
    public decimal AdjustmentsAfterTax { get; init; }

    /// <param name="invoice">The invoice with all its orders.</param>
    /// <param name="prices">The prices shown for the same invoice.</param>
    /// <param name="currencyService">Used for rounding. Null rounds with the default settings.</param>
    public static ShownInvoiceCharges For(Invoice invoice, ShownLinePrices prices, ICurrencyService? currencyService)
    {
        var effectiveCurrency = currencyService ?? DefaultCurrencies;
        var adjustments = InvoicePostTaxAdjustmentHelper.GetPostTaxAdjustmentsDelta(invoice, effectiveCurrency);
        var shipping = invoice.Orders is { Count: > 0 } ? invoice.Orders.Sum(o => o.ShippingCost) : 0m;
        var paymentFee = invoice.PaymentFee ?? 0m;

        // N-271: When a negative post-tax adjustment exceeds the pre-adjustment total (for example after an edit
        // removes or reduces items), invoice.Total is floored at 0. Clamp the shown adjustment to the portion that
        // actually applied so displayed rows still sum to 0 instead of a negative amount.
        if (invoice.Total == 0m && adjustments < 0m)
        {
            var preAdjustmentBase = prices.SubTotal - prices.Discount + shipping + paymentFee + prices.PaymentFeeDiscount +
                                    (invoice.PricesIncludeTax ? 0m : invoice.Tax);
            if (preAdjustmentBase >= 0m && preAdjustmentBase + adjustments < 0m)
            {
                adjustments = effectiveCurrency.Round(-preAdjustmentBase, prices.CurrencyCode);
            }
        }

        var charges = invoice.Orders is not { Count: > 0 }
            ? new ShownInvoiceCharges(0m, paymentFee)
            : For(
                prices,
                invoice.PricesIncludeTax,
                shipping,
                paymentFee,
                invoice.Tax,
                invoice.Total - adjustments,
                GetShippingTaxRate(invoice),
                InvoiceTaxShippingHelper.ResolveLockedInvoiceShippingPricesIncludeTax(invoice.ExtendedData, storeShippingPricesIncludeTax: false),
                effectiveCurrency);
        return charges with { AdjustmentsAfterTax = adjustments };
    }

    /// <summary>
    /// The same for totals that were calculated but not saved yet, such as the preview of an edit.
    /// </summary>
    /// <param name="total">The total without adjustments that were made after tax, which are not part of these rows.</param>
    /// <param name="shippingTaxRate">The tax rate on delivery, when known.</param>
    /// <param name="shippingIncludesTax">True when the delivery price is known to include tax.</param>
    public static ShownInvoiceCharges For(
        ShownLinePrices prices,
        bool pricesIncludeTax,
        decimal shipping,
        decimal paymentFee,
        decimal tax,
        decimal total,
        decimal? shippingTaxRate,
        bool shippingIncludesTax,
        ICurrencyService? currencyService)
    {
        currencyService ??= DefaultCurrencies;
        var stored = new ShownInvoiceCharges(shipping, paymentFee);
        var beforeDiscount = stored with { PaymentFee = paymentFee + prices.PaymentFeeDiscount };
        var gap = total - (prices.SubTotal - prices.Discount + shipping + beforeDiscount.PaymentFee + (pricesIncludeTax ? 0m : tax));
        if (gap == 0m)
        {
            return beforeDiscount;
        }

        // Anything other than the tax on delivery and the fee, for example on an imported invoice: show what is stored.
        if (Math.Abs(gap) > tax || pricesIncludeTax != gap > 0m)
        {
            return stored;
        }

        if (gap < 0m)
        {
            // Delivery is never all tax: then the total leaves the delivery out
            return shipping + gap > 0m && (shippingIncludesTax || IsTaxInShipping(-gap))
                ? beforeDiscount with { Shipping = shipping + gap }
                : stored;
        }

        if (shipping <= 0m)
        {
            return paymentFee <= 0m ? stored : beforeDiscount with { PaymentFee = beforeDiscount.PaymentFee + gap };
        }

        var shippingTax = paymentFee <= 0m ? gap : SplitOffShippingTax(gap, shipping, paymentFee, prices, shippingTaxRate, currencyService);
        return new ShownInvoiceCharges(shipping + shippingTax, beforeDiscount.PaymentFee + gap - shippingTax);

        // Older invoices do not say whether delivery includes tax. Only those with proportional delivery tax or a tax
        // provider have its rate; the others are shown as they are stored.
        bool IsTaxInShipping(decimal amount) =>
            shippingTaxRate is > 0m and { } rate &&
            Math.Abs(shipping - (shipping / (1m + (rate / 100m))) - amount) <= currencyService.FromMinorUnits(1, prices.CurrencyCode);
    }

    /// <summary>
    /// The part of the tax that belongs to delivery. The rate of the fee is on its line, but the rate of delivery is not
    /// always known, and delivery can include its tax already. So delivery gets what the fee does not need.
    /// </summary>
    private static decimal SplitOffShippingTax(
        decimal gap,
        decimal shipping,
        decimal paymentFee,
        ShownLinePrices prices,
        decimal? shippingTaxRate,
        ICurrencyService currencyService)
    {
        decimal Round(decimal amount) => currencyService.Round(amount, prices.CurrencyCode);

        var byRate = shippingTaxRate is { } rate ? Round(shipping * rate / 100m) : (decimal?)null;
        if (prices.PaymentFeeTaxRate is not { } feeTaxRate)
        {
            return Math.Clamp(byRate ?? Round(gap * shipping / (shipping + paymentFee)), 0m, gap);
        }

        var feeTax = Round(paymentFee * feeTaxRate / 100m);
        var shippingTax = Math.Clamp(gap - feeTax, 0m, gap);
        var minorUnit = currencyService.FromMinorUnits(1, prices.CurrencyCode);
        if (byRate is { } expected && expected <= gap && Math.Abs(expected - shippingTax) <= minorUnit)
        {
            return expected;
        }

        // A single minor unit is rounding, not tax on delivery.
        return feeTax > 0m && shippingTax <= minorUnit ? 0m : shippingTax;
    }

    private static decimal? GetShippingTaxRate(Invoice invoice) =>
        invoice.ExtendedData != null &&
        invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.EffectiveShippingTaxRate, out var raw) &&
        decimal.TryParse(Convert.ToString(raw.UnwrapJsonElement(), CultureInfo.InvariantCulture), NumberStyles.Number, CultureInfo.InvariantCulture, out var rate)
            ? rate
            : null;
}
