using System.Globalization;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Checkout.Extensions;

/// <summary>
/// Tells free delivery from a delivery cost that is not known yet: both are 0 on the basket.
/// </summary>
internal static class PendingShippingExtensions
{
    /// <summary>
    /// True when the basket has goods to deliver, but no delivery cost could be worked out yet.
    /// </summary>
    public static bool IsShippingPending(this Basket basket) =>
        basket.GetProtectedExtendedData().ContainsKey(Constants.ExtendedDataKeys.IsShippingPending);

    public static bool HasGoodsToDeliver(this Basket basket) =>
        basket.LineItems.Any(li => li.LineItemType == LineItemType.Product && !IsDigital(li));

    private static bool IsDigital(LineItem lineItem) =>
        lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsDigital, out var value) &&
        bool.TryParse(Convert.ToString(value.UnwrapJsonElement(), CultureInfo.InvariantCulture), out var isDigital) &&
        isDigital;
}
