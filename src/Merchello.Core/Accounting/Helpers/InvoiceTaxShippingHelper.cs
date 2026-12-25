using System.Globalization;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Models;

namespace Merchello.Core.Accounting.Helpers;

/// <summary>
/// Single source of truth for invoice/basket shipping-tax override resolution,
/// pre-VAT-adjusted order shipping reconciliation, and B2B tax-exempt gross display reconciliation.
/// </summary>
internal static class InvoiceTaxShippingHelper
{
    public static bool ResolveInvoiceShippingPricesIncludeTax(Invoice invoice, MerchelloSettings effectiveSettings)
    {
        return TryReadExtendedBool(invoice.ExtendedData, Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride, out var overridden)
            ? overridden
            : effectiveSettings.ShippingPricesIncludeTax;
    }

    /// <summary>
    /// Resolves whether an existing invoice's shipping was charged tax-inclusive, from what was locked on it:
    /// the tax-lifecycle snapshot written when the invoice was created/edited, then the Market
    /// <c>ShippingPricesIncludeTaxOverride</c>, then the owning store's <c>ShippingPricesIncludeTax</c> setting.
    /// Never assumes tax-inclusive shipping by default.
    /// </summary>
    public static bool ResolveLockedInvoiceShippingPricesIncludeTax(
        IReadOnlyDictionary<string, object>? invoiceExtendedData,
        bool storeShippingPricesIncludeTax)
    {
        if (TryReadExtendedBool(invoiceExtendedData, TaxLifecycleExtendedDataKeys.ShippingPricesIncludeTax, out var snapshot))
        {
            return snapshot;
        }

        return TryReadExtendedBool(invoiceExtendedData, Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride, out var overridden)
            ? overridden
            : storeShippingPricesIncludeTax;
    }

    public static bool ResolveBasketShippingPricesIncludeTax(Basket basket, MerchelloSettings effectiveSettings)
    {
        var protectedData = basket.GetProtectedExtendedData();
        if (protectedData.TryGetValue(Constants.ExtendedDataKeys.ShippingPricesIncludeTaxOverride, out var rawVal) &&
            bool.TryParse(rawVal, out var parsed))
        {
            return parsed;
        }

        return effectiveSettings.ShippingPricesIncludeTax;
    }

    public static bool IsInvoiceTaxExempt(Invoice invoice) => IsInvoiceTaxExempt(invoice.ExtendedData);

    public static bool IsInvoiceTaxExempt(IReadOnlyDictionary<string, object> invoiceExtendedData)
    {
        if (!invoiceExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsTaxExempt, out var isTaxExemptValue))
        {
            return false;
        }

        var unwrapped = isTaxExemptValue?.UnwrapJsonElement();
        if (unwrapped is bool b)
        {
            return b;
        }

        return unwrapped != null && bool.TryParse(unwrapped.ToString(), out var parsed) && parsed;
    }

    public static decimal ResolveRawOrderShippingCost(Order order, decimal? candidateCost = null)
    {
        var effectiveCost = Math.Max(0m, candidateCost ?? order.ShippingCost);

        if (TryGetOrderExtendedDecimal(order, Constants.ExtendedDataKeys.RawOrderShippingCost, out var storedRaw) &&
            TryGetOrderExtendedDecimal(order, Constants.ExtendedDataKeys.AdjustedOrderShippingCost, out var storedAdjusted) &&
            effectiveCost == storedAdjusted)
        {
            return Math.Max(0m, storedRaw);
        }

        return effectiveCost;
    }

    public static List<decimal> ResolveRawOrderShippingCosts(IReadOnlyList<Order> orders)
    {
        var rawCosts = new List<decimal>(orders.Count);
        foreach (var order in orders)
        {
            rawCosts.Add(ResolveRawOrderShippingCost(order));
        }

        return rawCosts;
    }

    /// <summary>
    /// Proportionally reconciles persisted Order.ShippingCost values to match VAT-stripped or
    /// cross-border-adjusted shipping totals while preserving each order's pre-VAT raw shipping cost
    /// in ExtendedData so subsequent recalculations never compound VAT adjustments.
    /// </summary>
    public static void ReconcileOrderShippingCosts(
        IReadOnlyList<Order> orders,
        IReadOnlyList<decimal> rawOrderShippings,
        decimal targetShippingTotal,
        string currencyCode,
        ICurrencyService currencyService)
    {
        if (orders.Count == 0 || rawOrderShippings.Count != orders.Count)
        {
            return;
        }

        var rawTotal = currencyService.Round(rawOrderShippings.Sum(), currencyCode);
        var roundedTarget = Math.Max(0m, currencyService.Round(targetShippingTotal, currencyCode));

        if (roundedTarget == rawTotal || rawTotal <= 0m)
        {
            for (var i = 0; i < orders.Count; i++)
            {
                orders[i].ShippingCost = currencyService.Round(rawOrderShippings[i], currencyCode);
                orders[i].ExtendedData.Remove(Constants.ExtendedDataKeys.RawOrderShippingCost);
                orders[i].ExtendedData.Remove(Constants.ExtendedDataKeys.AdjustedOrderShippingCost);
            }

            return;
        }

        var lastPositiveIdx = -1;
        for (var i = orders.Count - 1; i >= 0; i--)
        {
            if (rawOrderShippings[i] > 0m)
            {
                lastPositiveIdx = i;
                break;
            }
        }

        var allocated = 0m;
        for (var i = 0; i < orders.Count; i++)
        {
            var rawCost = rawOrderShippings[i];
            decimal adjusted;
            if (rawCost <= 0m)
            {
                adjusted = 0m;
            }
            else if (i == lastPositiveIdx)
            {
                adjusted = Math.Max(0m, currencyService.Round(roundedTarget - allocated, currencyCode));
            }
            else
            {
                adjusted = Math.Max(0m, currencyService.Round(roundedTarget * (rawCost / rawTotal), currencyCode));
                allocated += adjusted;
            }

            orders[i].ShippingCost = adjusted;
            orders[i].ExtendedData[Constants.ExtendedDataKeys.RawOrderShippingCost] =
                rawCost.ToString("G29", CultureInfo.InvariantCulture);
            orders[i].ExtendedData[Constants.ExtendedDataKeys.AdjustedOrderShippingCost] =
                adjusted.ToString("G29", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Reconciles displayed SubTotal and Discount for B2B tax-exempt gross-priced baskets/invoices
    /// so DisplaySubTotal - DisplayDiscount + DisplayShipping == DisplayTotal even when Discount > 0.
    /// </summary>
    public static (decimal SubTotal, decimal Discount) ReconcileTaxExemptGrossSubTotalAndDiscount(
        decimal subTotal,
        decimal discount,
        decimal adjustedSubTotal,
        decimal nonProductDiscount,
        string currencyCode,
        ICurrencyService currencyService)
    {
        if (adjustedSubTotal >= subTotal)
        {
            return (subTotal, discount);
        }

        var clampedNonProduct = Math.Clamp(nonProductDiscount, 0m, Math.Max(0m, discount));
        var productDiscount = Math.Max(0m, currencyService.Round(discount - clampedNonProduct, currencyCode));
        if (productDiscount <= 0m)
        {
            return (adjustedSubTotal, discount);
        }

        var grossPostDiscountProducts = Math.Max(0m, currencyService.Round(subTotal - productDiscount, currencyCode));
        if (grossPostDiscountProducts <= 0m || adjustedSubTotal >= grossPostDiscountProducts)
        {
            return (subTotal, discount);
        }

        var netRatio = adjustedSubTotal / grossPostDiscountProducts;
        var netProductDiscount = Math.Max(0m, currencyService.Round(productDiscount * netRatio, currencyCode));
        var netSubTotal = currencyService.Round(adjustedSubTotal + netProductDiscount, currencyCode);
        var reconciledDiscount = currencyService.Round(netProductDiscount + clampedNonProduct, currencyCode);
        return (netSubTotal, reconciledDiscount);
    }

    /// <summary>
    /// Resolves the part of an invoice's <c>Discount</c> that did not reduce products (payment-fee rewards and,
    /// when shipping was charged, free-shipping discounts) for <see cref="ReconcileTaxExemptGrossSubTotalAndDiscount"/>.
    /// </summary>
    public static decimal ResolveNonProductDiscount(
        IEnumerable<LineItem> invoiceLineItems,
        decimal invoiceDiscount,
        decimal totalShipping)
    {
        var rawShippingDiscount = 0m;
        var rawPaymentFeeDiscount = 0m;
        foreach (var lineItem in invoiceLineItems)
        {
            if (lineItem.LineItemType != LineItemType.Discount)
            {
                continue;
            }

            if (lineItem.IsShippingDiscount())
            {
                rawShippingDiscount += Math.Abs(lineItem.Amount);
            }

            if (lineItem.IsPaymentFeeDiscount())
            {
                rawPaymentFeeDiscount += Math.Abs(lineItem.Amount);
            }
        }

        var paymentFeeDiscount = Math.Min(rawPaymentFeeDiscount, invoiceDiscount);
        return paymentFeeDiscount +
            Math.Min(Math.Max(0m, totalShipping), Math.Min(rawShippingDiscount, Math.Max(0m, invoiceDiscount - paymentFeeDiscount)));
    }

    private static bool TryReadExtendedBool(IReadOnlyDictionary<string, object>? extendedData, string key, out bool value)
    {
        value = false;
        if (extendedData == null || !extendedData.TryGetValue(key, out var rawVal))
        {
            return false;
        }

        var unwrapped = rawVal?.UnwrapJsonElement();
        if (unwrapped is bool b)
        {
            value = b;
            return true;
        }

        return unwrapped != null && bool.TryParse(unwrapped.ToString(), out value);
    }

    private static bool TryGetOrderExtendedDecimal(Order order, string key, out decimal value)
    {
        value = 0m;
        if (!order.ExtendedData.TryGetValue(key, out var rawVal) || rawVal == null)
        {
            return false;
        }

        var unwrapped = rawVal.UnwrapJsonElement();
        if (unwrapped is decimal d)
        {
            value = d;
            return true;
        }

        return unwrapped != null &&
               decimal.TryParse(unwrapped.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value);
    }
}
