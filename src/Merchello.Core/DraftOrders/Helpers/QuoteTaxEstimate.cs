using System.Globalization;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.DraftOrders.Helpers;

/// <summary>
/// A quote that was saved while the tax provider of the store gave no answer. Its tax comes from the tax rates of the
/// store, so staff must know it, and nobody may promise it to a buyer when the store has no rate either.
/// </summary>
internal static class QuoteTaxEstimate
{
    public static bool IsEstimated(DraftOrder draft) => QuoteBasis.Get(draft)?.IsTaxEstimated == true;

    /// <summary>Whether nobody could tell the tax, so the quote has none.</summary>
    public static bool IsTaxUnknown(DraftOrder draft) => QuoteBasis.Get(draft)?.IsTaxUnknown == true;

    /// <summary>
    /// The rates the quote was calculated with, such as "Machine 20%, Stand 0%, delivery 20%", or null when its tax is unknown
    /// or does not come from the store.
    /// </summary>
    public static string? DescribeRates(DraftOrder draft)
    {
        if (QuoteBasis.Get(draft) is not { IsTaxEstimated: true, IsTaxUnknown: false } basis)
        {
            return null;
        }

        var rates = draft.LineItems
            .Where(line => line.IsTaxable)
            .OrderBy(line => line.SortOrder)
            .Select(line => Describe(line.Name, line.TaxRate))
            .ToList();
        if (draft.ShippingAmount > 0m)
        {
            rates.Add(Describe("delivery", basis.ShippingTaxRate ?? 0m));
        }

        return string.Join(", ", rates);

        static string Describe(string name, decimal rate) => $"{name} {rate.ToString("0.####", CultureInfo.InvariantCulture)}%";
    }

    /// <summary>Tells staff where the tax of the quote comes from, or null when the tax provider answered.</summary>
    public static string? Describe(DraftOrder draft) =>
        !IsEstimated(draft)
            ? null
            : IsTaxUnknown(draft)
                ? "The tax provider gave no answer and your store has no tax rate for these items, so the tax of this quote is not known yet. " +
                  "Save it again when the provider works, or add a tax rate to your store, before you send it."
                : $"The tax provider gave no answer, so the tax of this quote comes from the tax rates of your store: {DescribeRates(draft)}. " +
                  "Save it again when the provider works to get its tax.";

    /// <summary>
    /// Tells staff which lines have no tax although they are marked as taxable, because nothing says at what rate. Null when
    /// there are none, and when <see cref="Describe"/> has the rates already.
    /// </summary>
    public static string? DescribeLinesWithoutRate(DraftOrder draft)
    {
        if (draft.TaxExempt || IsEstimated(draft))
        {
            return null;
        }

        var names = draft.LineItems
            .Where(line => line is { IsTaxable: true, TaxGroupId: null, TaxRate: 0m, UnitPrice: > 0m } &&
                           DraftLineFacts.GetTypedRate(line) == null &&
                           !DraftLineFacts.HasProviderRate(line))
            .OrderBy(line => line.SortOrder)
            .Select(line => $"'{line.Name}'")
            .ToList();
        return names.Count == 0
            ? null
            : $"No tax was added for {string.Join(", ", names)}: marked as taxable, but without a tax group. " +
              "Edit the draft order and choose a tax group, or clear Taxable.";
    }

    /// <summary>
    /// Whether the store has no rate at all for the items. A rate of 0% that the store has for the destination is known.
    /// </summary>
    public static async Task<bool> HasNoRateAsync(
        DraftOrder draft,
        QuoteBasis basis,
        TaxCalculationSource taxSource,
        ITaxService taxService,
        CancellationToken ct)
    {
        // A rate that the provider gave before does not tell what the other items are taxed at
        var taxable = draft.LineItems.Where(line => line.IsTaxable).ToList();
        if (taxable.All(line => line.TaxRate > 0m) ||
            taxable.Any(line => DraftLineFacts.GetTypedRate(line) != null || (line.TaxRate > 0m && !DraftLineFacts.HasProviderRate(line))))
        {
            return false;
        }

        if (taxSource == TaxCalculationSource.Origin)
        {
            return true;
        }

        foreach (var taxGroupId in taxable.Select(line => line.TaxGroupId ?? Guid.Empty).Where(id => id != Guid.Empty).Distinct())
        {
            var rates = await taxService.GetRatesForTaxGroup(taxGroupId, ct) ?? [];
            if (rates.Any(rate =>
                    string.Equals(rate.CountryCode, basis.CountryCode, StringComparison.OrdinalIgnoreCase) &&
                    (rate.RegionCode == null || string.Equals(rate.RegionCode, basis.RegionCode, StringComparison.OrdinalIgnoreCase))))
            {
                return false;
            }
        }

        return true;
    }
}
