using System.Net;
using System.Text.Json;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Shipping.Extensions;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// The buyer of a quote pays the quoted delivery charge, so they may only pick what that charge covers.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class QuoteDeliveryHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private readonly QuoteShop _shop = new(site);

    public Task InitializeAsync() => _shop.OpenAsync();

    public Task DisposeAsync() => _shop.CloseAsync();

    [Theory]
    [InlineData(12.34, "Standard, Courier")] // Express is 25
    [InlineData(12, "Standard, Courier")]
    [InlineData(2, "Standard")] // Nothing is this cheap, so the cheapest
    [InlineData(0, "Standard")]
    public Task TypedCharge_OffersWhatItCovers(double charge, string offered) =>
        OfferedShouldBeAsync(offered, (decimal)charge, option: null, madeFor: _shop.CreateAddress(), deliverTo: _shop.CreateAddress("9 New Road", "M1 1AE"));

    [Fact]
    public Task ChosenOption_IsTheOnlyOne() =>
        OfferedShouldBeAsync("Express", 12.34m, _shop.ExpressId, _shop.CreateAddress(), _shop.CreateAddress("9 New Road", "M1 1AE"));

    [Fact]
    public Task ChosenOptionThatDoesNotGoToTheNewAddress_OffersWhatTheChargeCovers() =>
        OfferedShouldBeAsync("Standard, Courier", 12.34m, _shop.FerryId, _shop.CreateNorthernIrishAddress(), _shop.CreateAddress());

    [Theory]
    [InlineData(true, "Express")]
    [InlineData(false, "Standard, Courier")]
    public Task QuoteOpenedInVersion2142_FollowsTheSameRule(bool isOptionChosen, string offered) =>
        OfferedShouldBeAsync(
            offered, 12.34m, isOptionChosen ? _shop.ExpressId : null, _shop.CreateAddress(), _shop.CreateAddress("9 New Road", "M1 1AE"), isOld: true);

    [Fact]
    public async Task OptionThatIsNotOffered_IsRefused()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        await _shop.OpenLinkAsync(browser, quote);
        var state = await _shop.DeliverToAsync(browser, _shop.CreateAddress());
        var groupId = state.GetProperty("shippingGroups")[0].GetProperty("groupId").GetString()!;

        var chosen = await _shop.SendAsync(browser, HttpMethod.Post, "/api/merchello/checkout/shipping", new
        {
            selections = new Dictionary<string, string> { [groupId] = SelectionKeyExtensions.ForShippingOption(_shop.ExpressId) }
        });

        chosen.Status.ShouldNotBe(HttpStatusCode.OK, chosen.Body);
    }

    private async Task OfferedShouldBeAsync(
        string offered, decimal charge, Guid? option, AddressDto madeFor, AddressDto deliverTo, bool isOld = false)
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync(change: draft =>
        {
            draft.ShippingAmount = charge;
            draft.SelectedShippingOptionId = option;
            draft.BillingAddress = madeFor;
            draft.ShippingAddress = madeFor;
        });
        var basketId = await _shop.OpenLinkAsync(browser, quote);
        if (isOld)
        {
            await _shop.QueryAsync(async db =>
            {
                var basket = await db.Baskets.SingleAsync(x => x.Id == basketId);
                var data = basket.GetProtectedExtendedData();
                data.Remove("DraftQuote").ShouldBeTrue();
                basket.SetProtectedExtendedData(data);
                return await db.SaveChangesAsync();
            });
        }

        var shown = await _shop.DeliverToAsync(browser, deliverTo);
        OptionsOf(shown).ShouldBe((offered, charge));
        shown.GetProperty("basket").GetProperty("displayShipping").GetDecimal().ShouldBe(charge);
        var invoice = await _shop.PayAsync(browser);
        invoice.Orders!.Sum(x => x.ShippingCost).ShouldBe(charge);
    }

    private static (string Names, decimal Cost) OptionsOf(JsonElement shown)
    {
        var options = shown.GetProperty("shippingGroups").EnumerateArray().Single().GetProperty("shippingOptions").EnumerateArray().ToList();
        return (string.Join(", ", options.Select(x => x.GetProperty("name").GetString())), options.Select(x => x.GetProperty("cost").GetDecimal()).Distinct().Single());
    }
}
