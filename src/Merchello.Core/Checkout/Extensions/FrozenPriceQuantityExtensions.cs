using System.Globalization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Markets.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Checkout.Extensions;

/// <summary>
/// A frozen price is promised for the quantity it was given for, and more. The line keeps that quantity with its price.
/// </summary>
internal static class FrozenPriceQuantityExtensions
{
    /// <summary>
    /// Records the quantity break that gave the price. When the price does not say, that is the quantity of the line.
    /// </summary>
    public static void RecordPriceFromQuantity(this LineItem lineItem, ResolvedProductPrice price, bool isFrozen)
    {
        if (isFrozen)
        {
            lineItem.ExtendedData[Constants.ExtendedDataKeys.FrozenPriceFromQuantity] = price.MinQuantity ?? Math.Max(1, lineItem.Quantity);
        }
        else
        {
            lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.FrozenPriceFromQuantity);
        }
    }

    /// <summary>
    /// Returns the smallest quantity the price holds for, or null for a line that was frozen before this was recorded.
    /// </summary>
    public static int? GetPriceFromQuantity(this LineItem lineItem) =>
        lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.FrozenPriceFromQuantity, out var raw) &&
        int.TryParse(Convert.ToString(raw.UnwrapJsonElement(), CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var quantity)
            ? quantity
            : null;
}
