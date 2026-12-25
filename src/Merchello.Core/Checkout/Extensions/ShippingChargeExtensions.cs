using System.Text.Json;
using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Checkout.Extensions;

/// <summary>
/// The delivery charges of a basket that is sent from several places. Each becomes an order of its own and is converted on
/// its own, so in another currency their sum can differ by a cent from the converted sum.
/// </summary>
internal static class ShippingChargeExtensions
{
    /// <summary>
    /// The charges that make up this delivery cost: those just chosen, or those of the last calculation while the cost is
    /// still the same. Remembers them with the basket when there are several.
    /// </summary>
    public static IReadOnlyList<ShippingCharge> ResolveShippingCharges(
        this Dictionary<string, string> protectedData,
        IReadOnlyList<ShippingCharge>? charges,
        decimal shippingCost)
    {
        charges ??= Read(protectedData);
        if (charges is not { Count: > 1 } || charges.Sum(charge => charge.Cost) != shippingCost)
        {
            protectedData.Remove(Constants.ExtendedDataKeys.ShippingCharges);
            return [];
        }

        protectedData[Constants.ExtendedDataKeys.ShippingCharges] = JsonSerializer.Serialize(charges);
        return charges;
    }

    private static List<ShippingCharge>? Read(Dictionary<string, string> protectedData)
    {
        if (!protectedData.TryGetValue(Constants.ExtendedDataKeys.ShippingCharges, out var json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<List<ShippingCharge>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
