using System.Globalization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Accounting.Helpers;

/// <summary>
/// The tax rates of the store's own country that were taken out of an invoice's prices, for a tax-exempt buyer or a
/// destination with other rates. The lines only know the rate at the destination, so without this nobody could tell
/// later what the buyer paid for each line. Only used to show prices.
/// </summary>
internal static class InvoiceHomeTaxRates
{
    /// <summary>
    /// Keeps the rates on the invoice, or removes them when no tax was taken out. Call this when the totals are calculated.
    /// </summary>
    internal static void Save(Invoice invoice, IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup, bool isTaxTakenOut)
    {
        if (!isTaxTakenOut || homeTaxRatesByGroup is not { Count: > 0 })
        {
            invoice.ExtendedData.Remove(Constants.ExtendedDataKeys.HomeTaxRates);
            return;
        }

        invoice.ExtendedData[Constants.ExtendedDataKeys.HomeTaxRates] = string.Join(";", homeTaxRatesByGroup
            .OrderBy(rate => rate.Key)
            .Select(rate => $"{rate.Key:N}:{rate.Value.ToString(CultureInfo.InvariantCulture)}"));
    }

    /// <summary>
    /// The rates by tax group, or null for an invoice that has none, such as one from an earlier version.
    /// </summary>
    internal static IReadOnlyDictionary<Guid, decimal>? Read(Invoice invoice)
    {
        if (invoice.ExtendedData == null ||
            !invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.HomeTaxRates, out var raw) ||
            raw.UnwrapJsonElement()?.ToString() is not { Length: > 0 } text)
        {
            return null;
        }

        var rates = new Dictionary<Guid, decimal>();
        foreach (var part in text.Split(';'))
        {
            var separator = part.IndexOf(':');
            if (separator < 0 ||
                !Guid.TryParse(part[..separator], out var taxGroupId) ||
                !decimal.TryParse(part[(separator + 1)..], NumberStyles.Number, CultureInfo.InvariantCulture, out var rate))
            {
                return null;
            }

            rates[taxGroupId] = rate;
        }

        return rates;
    }
}
