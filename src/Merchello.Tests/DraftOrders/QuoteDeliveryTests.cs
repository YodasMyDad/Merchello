using Merchello.Core;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shipping.Models;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// The delivery options of a quote that is sent in several parcels, for one quoted charge.
/// </summary>
public class QuoteDeliveryTests
{
    private static readonly Guid Chosen = Guid.NewGuid();

    private readonly CurrencyService _currency = new(Options.Create(new MerchelloSettings()));

    [Theory]
    [InlineData(20, "5 8", "4 7")] // 9 for the cheapest of both, 11 to spare: 5.50 for each parcel
    [InlineData(9, "5", "4")]
    [InlineData(3, "5", "4")] // The charge does not even cover the cheapest
    public void NoCombinationCostsTheShopMoreThanTheCharge(double charge, string first, string second)
    {
        var result = Parcels([5m, 8m, 30m], [4m, 7m, 30m]);

        QuoteDelivery.Apply(Quote((decimal)charge), result, _currency);

        result.Groups.Select(x => string.Join(" ", x.AvailableShippingOptions.Select(o => o.Name))).ShouldBe([first, second]);
        result.Groups[0].AvailableShippingOptions.ShouldAllBe(x => x.Cost == (decimal)charge);
        result.Groups[1].AvailableShippingOptions.ShouldAllBe(x => x.Cost == 0m);
    }

    [Fact]
    public void ParcelWithoutTheChosenOption_GetsWhatTheChargeCovers()
    {
        var result = Parcels([5m, 30m], [4m, 7m]);
        result.Groups[0].AvailableShippingOptions[1].ShippingOptionId = Chosen;

        QuoteDelivery.Apply(Quote(12m), result, _currency);

        result.Groups[0].AvailableShippingOptions.ShouldHaveSingleItem().ShippingOptionId.ShouldBe(Chosen);
        result.Groups[1].AvailableShippingOptions.ShouldHaveSingleItem().Name.ShouldBe("4");
    }

    [Fact]
    public void PickupIsNotOffered_AndASelectionThatIsGoneIsForgotten()
    {
        var result = Parcels([5m, 30m, 0m]);
        var group = result.Groups[0];
        group.AvailableShippingOptions[2].IsLocalPickup = true;
        group.SelectedShippingOptionId = group.AvailableShippingOptions[1].SelectionKey;
        result.AvailablePickupLocations = [group.AvailableShippingOptions[2]];

        QuoteDelivery.Apply(Quote(12m), result, _currency);

        group.AvailableShippingOptions.ShouldHaveSingleItem().Name.ShouldBe("5");
        group.SelectedShippingOptionId.ShouldBeNull();
        result.AvailablePickupLocations.ShouldBeEmpty();
    }

    private static QuoteTerms Quote(decimal charge) =>
        new() { CurrencyCode = "GBP", CountryCode = "GB", Shipping = charge, ShippingOptionId = Chosen };

    private static OrderGroupingResult Parcels(params decimal[][] prices) => new()
    {
        Groups = prices.Select(options => new OrderGroup
        {
            AvailableShippingOptions = options
                .Select(price => new ShippingOptionInfo { ShippingOptionId = Guid.NewGuid(), Name = $"{price:0}", Cost = price })
                .ToList()
        }).ToList()
    };
}
