using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.DraftOrders.Models;

/// <summary>
/// What the merchant promised in a draft order, in the currency of the quote. The payment link stores it in the basket,
/// so checkout can keep the promise after prices, tax rates or exchange rates changed in the shop.
/// </summary>
internal sealed record QuoteTerms
{
    public required string CurrencyCode { get; init; }

    public decimal Discount { get; init; }

    public decimal Shipping { get; init; }

    public decimal Tax { get; init; }

    public decimal Total { get; init; }

    /// <summary>The country the tax of the quote was worked out for.</summary>
    public required string CountryCode { get; init; }

    /// <summary>The region the tax of the quote was worked out for, or null.</summary>
    public string? RegionCode { get; init; }

    /// <summary>
    /// The region in the delivery address staff saved, or null. Tax can have been worked out for the region of the
    /// billing address, when the delivery address has none.
    /// </summary>
    public string? DeliveryRegionCode { get; init; }

    /// <summary>Tells whether staff changed the billing address since the buyer opened the quote.</summary>
    public string? BillingAddressFingerprint { get; init; }

    /// <summary>Tells whether staff changed the delivery address since the buyer opened the quote.</summary>
    public string? DeliveryAddressFingerprint { get; init; }

    /// <summary>Whether the quoted delivery charge includes tax.</summary>
    public bool ShippingPricesIncludeTax { get; init; }

    /// <summary>
    /// Whether the quote replaced the home tax in its prices with that of the destination, or null when that is not known.
    /// Its lines are shown on the same basis, also after the setting changed.
    /// </summary>
    public bool? ReplacesHomeTax { get; init; }

    /// <summary>The delivery option the merchant chose, or null when they only typed a charge.</summary>
    public Guid? ShippingOptionId { get; init; }

    /// <summary>The tax of each line, in the order of the quote.</summary>
    public IReadOnlyList<QuoteLineTax> Lines { get; init; } = [];

    /// <summary>Multiplied by this, an amount of the quote becomes store currency.</summary>
    public decimal ToStoreRate { get; init; } = 1m;

    /// <summary>What the buyer pays, or null until the basket is calculated.</summary>
    public QuoteAmounts? Payable { get; init; }

    /// <summary>
    /// What version 2.14.2 asked for this quote, when that is not the total any more. A checkout page that was open during
    /// the upgrade still shows it. Null for a quote that this version put in the basket.
    /// </summary>
    public decimal? TotalBeforeUpgrade { get; init; }

    /// <summary>
    /// Reads the promise from a draft order. A draft without a delivery address is taxed for its billing address, and
    /// without that one for the store's default country: the same choice as when staff saved it.
    /// </summary>
    public static QuoteTerms From(DraftOrder draft, MerchelloSettings settings) => new QuoteTerms
    {
        CurrencyCode = draft.CurrencyCode,
        Discount = draft.DiscountAmount,
        Shipping = Math.Max(0m, draft.ShippingAmount),
        Tax = draft.Tax,
        Total = draft.Total,
        CountryCode = new[] { draft.ShippingAddress.CountryCode, draft.BillingAddress.CountryCode, settings.DefaultShippingCountry }
            .FirstOrDefault(code => !string.IsNullOrWhiteSpace(code)) ?? Constants.FallbackCountryCode,
        RegionCode = draft.ShippingAddress.CountyState?.RegionCode ?? draft.BillingAddress.CountyState?.RegionCode,
        DeliveryRegionCode = draft.ShippingAddress.CountyState?.RegionCode,
        ShippingPricesIncludeTax = settings.ShippingPricesIncludeTax,
        ReplacesHomeTax = draft.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.ReplacesHomeTax, out var value) &&
                          bool.TryParse(value.UnwrapJsonElement()?.ToString(), out var replacesHomeTax)
            ? replacesHomeTax
            : null,
        ShippingOptionId = draft.SelectedShippingOptionId is { } id && id != Guid.Empty ? id : null,
        Lines = draft.LineItems
            .OrderBy(line => line.SortOrder)
            .Select(line => new QuoteLineTax(line.TaxRate, line.IsTaxable))
            .ToList()
    }.WithAddressesOf(draft);

    /// <summary>Remembers the addresses of the draft order as they are now.</summary>
    public QuoteTerms WithAddressesOf(DraftOrder draft) => this with
    {
        BillingAddressFingerprint = QuoteBuyer.GetFingerprint(draft.BillingAddress),
        DeliveryAddressFingerprint = QuoteBuyer.GetFingerprint(QuoteBuyer.GetDelivery(draft))
    };
}
