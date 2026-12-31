using System.Text.Json.Nodes;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// A price list with a lower price from three pieces: an agent that changes the quantity gets the price of that quantity,
/// as a shopper does in the basket.
/// </summary>
[Collection("Integration Tests")]
public class UcpQuantityPriceTests(ServiceTestFixture fixture) : UcpAgentTestBase(fixture)
{
    private const decimal Delivery = 5m;

    public override void Dispose()
    {
        Settings.FreezeBasketPrices = false;
        base.Dispose();
    }

    [Fact]
    public async Task MorePieces_GetTheLowerPrice_AndThatIsCharged()
    {
        var product = await SeedWithQuantityPricesAsync();
        var id = (await CreateAsync(product))["id"]!.GetValue<string>();

        var session = await ChangeQuantityAsync(id, product, 3);

        Amount(session, "total").ShouldBe(3 * 1500 + 500);
        Json(await CompleteAsync(id, "plain"));
        await ShouldBeInvoicedAndChargedAsync(3 * 15m + Delivery);
    }

    [Fact]
    public async Task FewerPieces_GoBackToTheHigherPrice()
    {
        var product = await SeedWithQuantityPricesAsync();
        var created = await CreateAsync(product, change: r => r.LineItems = [Line(product, 3)]);
        Amount(created, "total").ShouldBe(3 * 1500 + 500);
        var id = created["id"]!.GetValue<string>();

        var session = await ChangeQuantityAsync(id, product, 2);

        Amount(session, "total").ShouldBe(2 * 2000 + 500);
        Json(await CompleteAsync(id, "plain"));
        await ShouldBeInvoicedAndChargedAsync(2 * 20m + Delivery);
    }

    [Fact]
    public async Task FromAPriceListToTheCatalogue_TakesTheCataloguePrice()
    {
        var product = await SeedWithQuantityPricesAsync(hasPriceForOne: false);
        var created = await CreateAsync(product, change: r => r.LineItems = [Line(product, 3)]);
        Amount(created, "total").ShouldBe(3 * 1500 + 500);

        var session = await ChangeQuantityAsync(created["id"]!.GetValue<string>(), product, 1);

        Amount(session, "total").ShouldBe(2500 + 500);
    }

    [Fact]
    public async Task ACart_GetsTheSamePrice()
    {
        var product = await SeedWithQuantityPricesAsync();
        var cart = Json(await Adapter.CreateCartAsync(new UcpCreateCartRequestDto { Currency = Currency, LineItems = [Line(product)] }, Agent));

        cart = Json(await Adapter.UpdateCartAsync(
            cart["id"]!.GetValue<string>(), new UcpUpdateCartRequestDto { LineItems = [Line(product, 3)] }, Agent));

        Amount(cart, "subtotal").ShouldBe(3 * 1500);
    }

    [Theory]
    [InlineData(1, 3, 15, 15)]  // a lower price for more pieces counts
    [InlineData(1, 3, 25, 20)]  // a higher one does not
    [InlineData(3, 1, 15, 20)]  // the price for three does not hold for one
    public async Task AFrozenPrice_FollowsTheRuleOfTheBasket(int before, int after, int priceForThree, int expected)
    {
        Settings.FreezeBasketPrices = true;
        var product = await SeedWithQuantityPricesAsync(priceForThree: priceForThree);
        var id = (await CreateAsync(product))["id"]!.GetValue<string>();
        if (before != 1)
        {
            await ChangeQuantityAsync(id, product, before);
        }

        var session = await ChangeQuantityAsync(id, product, after);

        Amount(session, "total").ShouldBe((after * expected * 100) + 500);
    }

    private async Task<JsonNode> ChangeQuantityAsync(string id, Product product, int quantity) =>
        Json(await Adapter.UpdateSessionAsync(id, new UcpUpdateSessionRequestDto { LineItems = [Line(product, quantity)] }, Agent));

    private async Task<Product> SeedWithQuantityPricesAsync(bool hasPriceForOne = true, decimal priceForThree = 15m)
    {
        var product = await SeedProductAsync();
        var market = (await Fixture.GetService<IMarketService>().CreateMarketAsync(new CreateMarketDto
        {
            Name = "US", Alias = "us", CurrencyCode = "USD", CountryCodes = ["US"]
        })).ResultObject.ShouldNotBeNull();
        var priceLists = Fixture.GetService<IPriceListService>();
        var list = (await priceLists.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = "Quantity", Alias = "quantity", CurrencyCode = "USD", Priority = 10,
            Assignments = [new PriceListAssignmentInputDto { AssignmentType = PriceListAssignmentType.Market, MarketId = market.Id }]
        })).ResultObject.ShouldNotBeNull();
        List<UpsertPriceListEntryDto> entries = [new() { ProductId = product.Id, CurrencyCode = "USD", Price = priceForThree, MinQuantity = 3 }];
        if (hasPriceForOne)
        {
            entries.Add(new() { ProductId = product.Id, CurrencyCode = "USD", Price = 20m, MinQuantity = 1 });
        }

        (await priceLists.UpsertEntriesAsync(list.Id, entries)).Success.ShouldBeTrue();
        Fixture.DbContext.ChangeTracker.Clear();
        return product;
    }
}
