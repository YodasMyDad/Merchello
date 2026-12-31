using System.Globalization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// The record of how many units of each line have no reservation, because a late payment reopened the order and the stock
/// was gone. Every other unit of an order is reserved until it is shipped, so an order without this record holds
/// everything it needs. Whoever changes what is reserved for an order, or how many units it has, keeps this record right
/// in the same save. Lines that never reserve are not in it (see <see cref="OrderGoods.HoldsStock"/>).
/// </summary>
internal static class UnreservedStock
{
    private const string Key = "LatePaymentUnreservedStock";

    public static bool Has(Order order) => order.ExtendedData.ContainsKey(Key);

    /// <summary>
    /// Units without a reservation, by line.
    /// </summary>
    public static Dictionary<Guid, int> Get(Order order) => Get(order.ExtendedData);

    public static Dictionary<Guid, int> Get(IReadOnlyDictionary<string, object> orderData)
    {
        Dictionary<Guid, int> units = [];
        if (!orderData.TryGetValue(Key, out var raw))
        {
            return units;
        }

        foreach (var entry in (raw.UnwrapJsonElement()?.ToString() ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry.Split(':') is [var id, var count] &&
                Guid.TryParse(id, out var lineId) &&
                int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var quantity) &&
                quantity > 0)
            {
                units[lineId] = quantity;
            }
        }

        return units;
    }

    public static void Set(Order order, IEnumerable<KeyValuePair<Guid, int>> units)
    {
        var value = string.Join(
            ',',
            units.Where(unit => unit.Value > 0).Select(unit => FormattableString.Invariant($"{unit.Key}:{unit.Value}")));
        if (value.Length > 0)
        {
            order.ExtendedData[Key] = value;
        }
        else
        {
            order.ExtendedData.Remove(Key);
        }
    }

    /// <summary>
    /// Takes units off a line, first the ones without a reservation.
    /// </summary>
    /// <returns>How many of them were reserved, so that stock can be given back.</returns>
    public static int Take(Order order, Guid lineId, int quantity)
    {
        var units = Get(order);
        var unreserved = Math.Min(quantity, units.GetValueOrDefault(lineId));
        if (unreserved > 0)
        {
            units[lineId] -= unreserved;
            Set(order, units);
        }

        return quantity - unreserved;
    }
}
