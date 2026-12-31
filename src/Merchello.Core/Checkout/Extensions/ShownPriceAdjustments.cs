using System.Text.Json;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Providers.Models;
using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Checkout.Extensions;

/// <summary>
/// What price adjusters added to or took off the basket the shopper sees. The order takes these over: asked again, an
/// adjuster can give another amount, such as a share of a total that is a cent off after converting it back.
/// </summary>
internal sealed record ShownPriceAdjustments
{
    /// <summary>In store currency, before tax.</summary>
    public required List<PriceAdjustment> PriceAdjustments { get; init; }

    /// <summary>The tax rate of a taxed charge.</summary>
    public required decimal TaxRate { get; init; }

    /// <summary>In store currency, after tax.</summary>
    public required List<PriceAdjustment> AmountAdjustments { get; init; }

    /// <summary>The amounts of the basket that these belong to. With any other amounts they are out of date.</summary>
    public required string StoreAmounts { get; init; }

    /// <summary>Remembers these with the basket.</summary>
    public void Save(Dictionary<string, string> protectedData) =>
        protectedData[Constants.ExtendedDataKeys.ShownPriceAdjustments] = JsonSerializer.Serialize(this);

    /// <summary>
    /// The adjustments of the basket as it is now, or null when they are not known.
    /// </summary>
    public static ShownPriceAdjustments? Read(Basket basket)
    {
        if (!basket.GetProtectedExtendedData().TryGetValue(Constants.ExtendedDataKeys.ShownPriceAdjustments, out var json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ShownPriceAdjustments>(json) is { } shown &&
                   shown.StoreAmounts == OrderCurrencyTotals.DescribeStoreAmounts(basket)
                ? shown
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
