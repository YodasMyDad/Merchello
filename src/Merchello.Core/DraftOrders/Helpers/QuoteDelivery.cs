using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;

namespace Merchello.Core.DraftOrders.Helpers;

/// <summary>
/// The delivery options of a quote. The buyer pays the quoted charge whichever they pick, so they are offered what the
/// merchant chose, or else only what the quoted charge covers. When the shop can deliver to an address, there is always
/// an option.
/// </summary>
internal static class QuoteDelivery
{
    /// <summary>Leaves only the options of the quote, at the quoted charge.</summary>
    public static void Apply(QuoteTerms quote, OrderGroupingResult result, ICurrencyService currencyService)
    {
        result.AvailablePickupLocations = [];
        Limit(quote, result.Groups.Select(group => group.AvailableShippingOptions).ToList(), currencyService);
        foreach (var group in result.Groups.Where(group => !IsOffered(group.AvailableShippingOptions, group.SelectedShippingOptionId)))
        {
            group.SelectedShippingOptionId = null;
        }
    }

    /// <summary>Leaves only the options of the quote, at the quoted charge.</summary>
    public static void Apply(QuoteTerms quote, ShippingSelectionResult result, ICurrencyService currencyService)
    {
        result.AvailablePickupLocations = [];
        Limit(quote, result.WarehouseGroups.Select(group => group.AvailableShippingOptions).ToList(), currencyService);
        foreach (var group in result.WarehouseGroups.Where(group => !IsOffered(group.AvailableShippingOptions, group.SelectedShippingOptionId)))
        {
            group.SelectedShippingOptionId = null;
        }
    }

    /// <summary>
    /// One quoted charge pays for every parcel. What it leaves after the cheapest way to send them all is shared equally,
    /// so no combination of options costs the shop more than the charge. The first parcel shows the charge.
    /// </summary>
    private static void Limit(QuoteTerms quote, List<List<ShippingOptionInfo>> parcels, ICurrencyService currencyService)
    {
        decimal NormalPrice(ShippingOptionInfo option) =>
            currencyService.Round(option.Cost / quote.ToStoreRate, quote.CurrencyCode);

        foreach (var options in parcels)
        {
            options.RemoveAll(option => option.IsLocalPickup);
            if (options.Any(option => IsChosen(quote, option)))
            {
                options.RemoveAll(option => !IsChosen(quote, option));
            }
        }

        var parcelsWithOptions = parcels.Where(options => options.Count > 0).ToList();
        var parcelsToChoose = parcelsWithOptions.Count(options => options.Count > 1);
        var spare = parcelsToChoose > 0
            ? (quote.Shipping - parcelsWithOptions.Sum(options => options.Min(NormalPrice))) / parcelsToChoose
            : 0m;
        foreach (var options in parcelsWithOptions)
        {
            var cheapest = options.MinBy(option => option.Cost)!;
            var limit = NormalPrice(cheapest) + spare;
            options.RemoveAll(option => option != cheapest && NormalPrice(option) > limit);
            options.Sort((left, right) => left.Cost.CompareTo(right.Cost));
            foreach (var option in options)
            {
                // Not rounded, so it is the quoted charge again in the currency of the quote
                option.Cost = options == parcelsWithOptions[0] ? quote.Shipping * quote.ToStoreRate : 0m;
                option.RatesIncludeTax = false;
            }
        }
    }

    private static bool IsChosen(QuoteTerms quote, ShippingOptionInfo option) =>
        quote.ShippingOptionId.HasValue && option.ShippingOptionId == quote.ShippingOptionId;

    private static bool IsOffered(List<ShippingOptionInfo> options, string? selectionKey) =>
        options.Any(option => string.Equals(option.SelectionKey, selectionKey, StringComparison.OrdinalIgnoreCase));
}
