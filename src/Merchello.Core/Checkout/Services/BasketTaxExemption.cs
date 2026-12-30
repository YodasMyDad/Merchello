using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Whether the buyer of a basket pays no tax, as its last calculation found. Use it for prices that are shown and for
/// thresholds that include tax. The calculation itself asks <see cref="CustomerTaxExemption"/>, which never believes what
/// the basket says about a customer.
/// </summary>
internal static class BasketTaxExemption
{
    /// <summary>
    /// A merchant's decision on a draft order comes first. <see cref="Basket.IsTaxExempt"/> only lives as long as the
    /// request that calculated the basket, so a loaded basket carries the answer in its protected data.
    /// </summary>
    public static bool IsExempt(Basket basket)
    {
        var protectedData = basket.GetProtectedExtendedData();
        return Read(protectedData, Constants.ExtendedDataKeys.IsTaxExempt) ??
               (basket.IsTaxExempt || Read(protectedData, Constants.ExtendedDataKeys.CalculatedTaxExempt) == true);
    }

    /// <summary>
    /// The same, and also for a basket with taxable items on which no tax was charged at all.
    /// </summary>
    public static bool IsShownWithoutTax(Basket basket) =>
        IsExempt(basket) ||
        (Read(basket.GetProtectedExtendedData(), Constants.ExtendedDataKeys.IsTaxExempt) == null &&
         basket.Tax == 0m &&
         basket.AdjustedSubTotal > 0m &&
         basket.LineItems.Any(li =>
             li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon &&
             li.IsTaxable && li.TaxRate > 0m));

    /// <summary>
    /// Keeps what a calculation found out, for the rest of the calculation and for whoever loads the basket later.
    /// </summary>
    public static void Remember(Basket basket, bool isExempt)
    {
        basket.IsTaxExempt = isExempt;
        var protectedData = basket.GetProtectedExtendedData();
        if (isExempt)
        {
            protectedData[Constants.ExtendedDataKeys.CalculatedTaxExempt] = "true";
        }
        else if (!protectedData.Remove(Constants.ExtendedDataKeys.CalculatedTaxExempt))
        {
            return;
        }

        basket.SetProtectedExtendedData(protectedData);
    }

    private static bool? Read(Dictionary<string, string> protectedData, string key) =>
        protectedData.TryGetValue(key, out var text) && bool.TryParse(text, out var value) ? value : null;
}
