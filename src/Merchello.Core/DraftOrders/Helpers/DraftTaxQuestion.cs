using Merchello.Core.DraftOrders.Extensions;
using Merchello.Core.DraftOrders.Models;

namespace Merchello.Core.DraftOrders.Helpers;

/// <summary>
/// The tax provider is asked before a draft order is locked, so somebody can save the draft order while it answers. The
/// answer only counts for the draft order that was asked about.
/// </summary>
internal static class DraftTaxQuestion
{
    /// <summary>
    /// Whether two reads of a draft order ask the provider the same: what <see cref="DraftOrderQuoteFingerprint"/> covers,
    /// and also the complete addresses, because a provider can tax by postcode, the customer, whose exemption number it
    /// gets, whether each price includes tax, and where each rate comes from.
    /// </summary>
    public static bool IsSame(DraftOrder asked, DraftOrder now) =>
        DraftOrderQuoteFingerprint.Matches(DraftOrderQuoteFingerprint.Compute(asked), now) &&
        QuoteBuyer.AreSame(asked.BillingAddress, now.BillingAddress) &&
        QuoteBuyer.AreSame(asked.ShippingAddress, now.ShippingAddress) &&
        asked.CustomerId == now.CustomerId &&
        string.Equals(asked.CustomerEmail?.Trim(), now.CustomerEmail?.Trim(), StringComparison.OrdinalIgnoreCase) &&
        QuoteBasis.Get(asked) == QuoteBasis.Get(now) &&
        GetLineFacts(asked).SequenceEqual(GetLineFacts(now));

    private static IEnumerable<(Guid Id, bool? PricesIncludeTax, decimal? TypedRate, bool HasProviderRate, decimal? StoreCost)> GetLineFacts(DraftOrder draft) =>
        draft.LineItems
            .OrderBy(line => line.Id)
            .Select(line => (line.Id, line.GetPricesIncludeTax(), DraftLineFacts.GetTypedRate(line), DraftLineFacts.HasProviderRate(line), DraftLineFacts.GetStoreCost(line)));
}
