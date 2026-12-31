using System.Text.Json;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.DraftOrders.Models;

/// <summary>
/// What the tax of a quote was worked out from when staff saved it. The draft order keeps it, so the order it becomes does
/// not depend on settings that were changed since. A draft order saved before this was kept has none.
/// </summary>
internal sealed record QuoteBasis
{
    private const string Key = "QuoteBasis";

    public required string CountryCode { get; init; }

    public string? RegionCode { get; init; }

    /// <summary>Whether the delivery charge includes tax.</summary>
    public bool ShippingPricesIncludeTax { get; init; }

    /// <summary>The tax rate of the delivery charge in percent, or null when it is not taxed.</summary>
    public decimal? ShippingTaxRate { get; init; }

    /// <summary>
    /// Whether the home tax in the prices was replaced with that of the destination (cross-border dynamic VAT), or null when
    /// that is not known.
    /// </summary>
    public bool? ReplacesHomeTax { get; init; }

    /// <summary>
    /// Whether the store has a tax provider that gave no answer, so the tax comes from the tax rates of the store.
    /// </summary>
    public bool IsTaxEstimated { get; init; }

    /// <summary>Whether the store had no rate either, so the quote has no tax although it needs one.</summary>
    public bool IsTaxUnknown { get; init; }

    public static QuoteBasis? Get(DraftOrder draft) =>
        draft.ExtendedData.TryGetValue(Key, out var value) &&
        value.UnwrapJsonElement()?.ToString() is { Length: > 0 } json
            ? JsonSerializer.Deserialize<QuoteBasis>(json)
            : null;

    /// <summary>Keeps the basis in the draft order, or removes the one it has.</summary>
    public static void Set(DraftOrder draft, QuoteBasis? basis)
    {
        if (basis == null)
        {
            draft.ExtendedData.Remove(Key);
        }
        else
        {
            draft.ExtendedData[Key] = JsonSerializer.Serialize(basis);
        }
    }
}
