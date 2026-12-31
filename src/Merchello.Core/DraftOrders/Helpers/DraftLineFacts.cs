using System.Globalization;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.DraftOrders.Helpers;

/// <summary>
/// What a line of a draft order keeps besides its amounts: what it costs the store, and where its tax rate comes from. The
/// line shows the cost in the currency of the quote. When it came from the product, the line also keeps the exact amount
/// in store currency, so no exchange rate changes it.
/// </summary>
internal static class DraftLineFacts
{
    private const string StoreCostKey = "CostInStoreCurrency";
    private const string RateSourceKey = "TaxRateSource";
    private const string TypedRateKey = "TypedTaxRate";

    /// <summary>The cost in store currency, or null when staff typed the cost in the currency of the quote.</summary>
    public static decimal? GetStoreCost(DraftOrderLineItem line) => GetDecimal(line, StoreCostKey);

    /// <summary>
    /// The same for an order made from the draft order. A draft order saved before the cost was kept has the cost of a
    /// product in store currency in the line itself.
    /// </summary>
    public static decimal? GetStoreCost(DraftOrder draft, DraftOrderLineItem line) =>
        GetStoreCost(line) ?? (line.ProductId.HasValue && QuoteBasis.Get(draft) == null ? line.Cost : null);

    public static void SetStoreCost(DraftOrderLineItem line, decimal cost) => line.ExtendedData[StoreCostKey] = cost;

    /// <summary>
    /// The tax rate that staff typed, or null. It is kept while the buyer is tax exempt and the line has no rate. A line saved
    /// before this was kept has a typed rate when no tax group explains it.
    /// </summary>
    public static decimal? GetTypedRate(DraftOrderLineItem line) =>
        GetDecimal(line, TypedRateKey) ??
        (!line.ExtendedData.ContainsKey(RateSourceKey) && line is { TaxGroupId: null, TaxRate: > 0m } ? line.TaxRate : null);

    public static void SetTypedRate(DraftOrderLineItem line, decimal rate)
    {
        line.ExtendedData[RateSourceKey] = nameof(DraftTaxRateSource.Typed);
        line.ExtendedData[TypedRateKey] = rate;
    }

    /// <summary>Whether the rate of the line is an earlier answer of the tax provider.</summary>
    public static bool HasProviderRate(DraftOrderLineItem line) =>
        line.ExtendedData.TryGetValue(RateSourceKey, out var source) &&
        source.UnwrapJsonElement()?.ToString() == nameof(DraftTaxRateSource.Provider);

    /// <summary>Remembers who gave the line a rate that staff did not type.</summary>
    public static void SetRateSource(DraftOrderLineItem line, DraftTaxRateSource source) =>
        line.ExtendedData[RateSourceKey] = source.ToString();

    /// <summary>Gives a line the source of the rate of another version of it.</summary>
    public static void CopyRateSource(DraftOrderLineItem from, DraftOrderLineItem to)
    {
        foreach (var key in new[] { RateSourceKey, TypedRateKey })
        {
            if (from.ExtendedData.TryGetValue(key, out var value))
            {
                to.ExtendedData[key] = value;
            }
            else
            {
                to.ExtendedData.Remove(key);
            }
        }
    }

    /// <summary>
    /// The tax rate that staff typed for a line they save, or null when the store or its tax provider decides. The rate a
    /// client was given is not a typed one when it comes back.
    /// </summary>
    /// <param name="line">The line as staff send it.</param>
    /// <param name="savedLine">The saved line with the same id, or null.</param>
    /// <param name="savedLines">All saved lines. A client that sends no ids can still send a rate back.</param>
    /// <param name="taxGroupId">The tax group of the line now.</param>
    public static decimal? ResolveTypedRate(
        CreateDraftOrderLineItemDto line,
        DraftOrderLineItem? savedLine,
        IReadOnlyCollection<DraftOrderLineItem> savedLines,
        Guid? taxGroupId)
    {
        if (!line.IsTaxable)
        {
            return null;
        }

        if (line is { IsManualTaxRateOverride: true, TaxRate: { } typed })
        {
            return typed;
        }

        if (savedLine != null &&
            savedLine.ProductId == line.ProductId &&
            savedLine.TaxGroupId == taxGroupId &&
            (line.TaxRate == null || line.TaxRate == savedLine.TaxRate))
        {
            return GetTypedRate(savedLine);
        }

        var isSentBack = savedLine == null &&
                         savedLines.Any(saved => saved.TaxGroupId == null && saved.TaxRate == line.TaxRate && GetTypedRate(saved) == null);
        return taxGroupId.HasValue || isSentBack ? null : line.TaxRate;
    }

    private static decimal? GetDecimal(DraftOrderLineItem line, string key) =>
        line.ExtendedData.TryGetValue(key, out var value) && value.UnwrapJsonElement() is { } number
            ? Convert.ToDecimal(number, CultureInfo.InvariantCulture)
            : null;
}
