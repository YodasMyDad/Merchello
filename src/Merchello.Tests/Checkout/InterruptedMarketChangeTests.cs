using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Tests.Protocols;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The page gives up a delivery quote when the shopper changes the address again, and a request can fail or collide with
/// another one. The basket then keeps its old country with the prices of that country, so the next request sees the
/// change and prices the basket again.
/// </summary>
[Collection("Integration Tests")]
public class InterruptedMarketChangeTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    public enum Step { Quote, PartialAddress, FullAddress }

    [Theory]
    [InlineData(Step.Quote, false)]
    [InlineData(Step.Quote, true)]
    [InlineData(Step.PartialAddress, false)]
    [InlineData(Step.PartialAddress, true)]
    [InlineData(Step.FullAddress, false)]
    [InlineData(Step.FullAddress, true)]
    public async Task AfterAnAbortedRequest_TheNextOneGivesThePriceOfTheNewCountry(Step step, bool freeze)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze);
        var basketId = (await shop.AddAsync("FR", "EUR", 1)).Id;

        await Should.ThrowAsync<OperationCanceledException>(() => MoveToGermanyAsync(
            shop,
            shop.CreateCheckout(WithInterruptedPricing(() => throw new OperationCanceledException())),
            basketId,
            step));
        await ShouldFitTogetherAsync(shop, basketId);
        await MoveToGermanyAsync(shop, shop.Checkout, basketId, step);

        await ShouldBeGermanAsync(shop, basketId);
    }

    /// <summary>The request then starts again by itself.</summary>
    [Theory]
    [InlineData(Step.Quote)]
    [InlineData(Step.PartialAddress)]
    [InlineData(Step.FullAddress)]
    public async Task WhenAnotherRequestSavesFirst_TheBasketStillGetsThePriceOfTheNewCountry(Step step)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: false);
        var basketId = (await shop.AddAsync("FR", "EUR", 1)).Id;
        var checkout = shop.CreateCheckout(WithInterruptedPricing(() => SaveInAnotherRequestAsync(basketId)));

        await MoveToGermanyAsync(shop, checkout, basketId, step);

        await ShouldBeGermanAsync(shop, basketId);
    }

    /// <summary>The order takes its address from the checkout session, and its prices from the basket.</summary>
    [Theory]
    [InlineData(Step.Quote)]
    [InlineData(Step.FullAddress)]
    public async Task OnceTheSessionHasTheNewCountry_AnAbortNoLongerStopsTheBasket(Step step)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: false);
        var basketId = (await shop.AddAsync("FR", "EUR", 1)).Id;
        using var request = new CancellationTokenSource();
        var checkout = shop.CreateCheckout(InterruptedService<ICheckoutSessionService>.CreateAfter(
            fixture.GetService<ICheckoutSessionService>(),
            request.CancelAsync,
            nameof(ICheckoutSessionService.SaveAddressesAsync)));

        try
        {
            await MoveToGermanyAsync(shop, checkout, basketId, step, request.Token);
        }
        catch (OperationCanceledException)
        {
            // What comes after the basket may stop
        }

        (await fixture.GetService<ICheckoutSessionService>().GetSessionAsync(basketId)).ShippingAddress.CountryCode.ShouldBe("DE");
        await ShouldBeGermanAsync(shop, basketId);
    }

    /// <summary>
    /// The country picker of the shop, in another tab, changes the basket but not the address of the checkout.
    /// </summary>
    [Theory]
    [InlineData("FR", false)]
    [InlineData("DE", true)]
    public async Task AnOrderIsOnlyMadeWithThePricesOfItsOwnCountry(string pickedCountry, bool isOrdered)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: false);
        var basketId = (await shop.AddAsync("FR", "EUR", 1)).Id;
        await MoveToGermanyAsync(shop, shop.Checkout, basketId, Step.FullAddress);
        await MoveToGermanyAsync(shop, shop.Checkout, basketId, Step.Quote);
        var basket = await shop.LoadAsync(basketId);
        await shop.Checkout.RefreshBasketMarketPricingAsync(basket, pickedCountry, "EUR");
        await shop.Checkout.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = pickedCountry });
        await shop.Checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        var session = await fixture.GetService<ICheckoutSessionService>().GetSessionAsync(basketId);

        var order = await fixture.GetService<IInvoiceService>().CreateOrderFromBasketAsync(basket, session);

        order.Success.ShouldBe(isOrdered, string.Join("; ", order.Messages.Select(m => m.Message)));
        if (isOrdered)
        {
            order.ResultObject!.MarketId.ShouldBe(shop.Germany.Id);
        }
    }

    /// <summary>France has a list price in euro only.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AfterAnAbortedChangeOfCurrency_TheNextOneGivesItsPrice(bool isChosenByShopper)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: false);
        var basketId = (await shop.AddAsync("FR", "USD", 1)).Id;
        (await GetProductLineAsync(shop, basketId)).PresentmentUnitPriceOverride.ShouldBeNull();

        await Should.ThrowAsync<OperationCanceledException>(() => ChangeAsync(shop.CreateCheckout(InterruptedService<IProductService>.Create(
            fixture.GetService<IProductService>(),
            () => throw new OperationCanceledException(),
            nameof(IProductService.GetVariantsByIds)))));
        await ChangeAsync(shop.Checkout);

        (await shop.LoadAsync(basketId)).Currency.ShouldBe("EUR");
        (await GetProductLineAsync(shop, basketId)).PresentmentUnitPriceOverride.ShouldBe(80m);

        async Task ChangeAsync(ICheckoutService checkout)
        {
            var basket = await shop.LoadAsync(basketId);
            if (isChosenByShopper)
            {
                shop.OpenBasket(basketId);
                fixture.MockHttpContext.HttpContext!.Items.Clear();
                (await checkout.ConvertBasketCurrencyAsync(new ConvertBasketCurrencyParameters { NewCurrencyCode = "EUR" }))
                    .Success.ShouldBeTrue();
            }
            else
            {
                await checkout.EnsureBasketCurrencyAsync(new EnsureBasketCurrencyParameters { Basket = basket, CurrencyCode = "EUR", CurrencySymbol = "€" });
            }
        }
    }

    /// <summary>The currency of the new country is what comes right before its prices.</summary>
    private IBasketCalculationService WithInterruptedPricing(Func<Task> interruption) => InterruptedService<IBasketCalculationService>.Create(
        fixture.GetService<IBasketCalculationService>(),
        interruption,
        nameof(IBasketCalculationService.SyncBasketCurrencyToCountryAsync));

    private async Task SaveInAnotherRequestAsync(Guid basketId)
    {
        await using var db = fixture.CreateDbContext();
        var basket = db.Baskets.Single(b => b.Id == basketId);
        basket.ConcurrencyStamp = Guid.NewGuid().ToString();
        await db.SaveChangesAsync();
    }

    private static async Task MoveToGermanyAsync(
        MarketPricedShop shop, ICheckoutService checkout, Guid basketId, Step step, CancellationToken ct = default)
    {
        var basket = await shop.LoadAsync(basketId);
        if (step == Step.Quote)
        {
            await checkout.InitializeCheckoutAsync(new InitializeCheckoutParameters { Basket = basket, CountryCode = "DE" }, ct);
            return;
        }

        var saved = await checkout.SaveAddressesAsync(
            new SaveAddressesParameters
            {
                Basket = basket,
                Email = "a@example.com",
                BillingAddress = new AddressDto
                {
                    Name = "A B", Email = "a@example.com", AddressOne = "1 St", TownCity = "Berlin", PostalCode = "10115", CountryCode = "DE"
                },
                ShippingSameAsBilling = true,
                IsPartial = step == Step.PartialAddress
            },
            ct);
        saved.Success.ShouldBeTrue(string.Join("; ", saved.Messages.Select(m => m.Message)));
    }

    private static async Task ShouldFitTogetherAsync(MarketPricedShop shop, Guid basketId)
    {
        var basket = await shop.LoadAsync(basketId);
        basket.MarketId.ShouldBe(basket.ShippingAddress.CountryCode == "DE" ? shop.Germany.Id : shop.France.Id);
    }

    private static async Task ShouldBeGermanAsync(MarketPricedShop shop, Guid basketId)
    {
        var basket = await shop.LoadAsync(basketId);
        var line = await GetProductLineAsync(shop, basketId);
        basket.ShippingAddress.CountryCode.ShouldBe("DE");
        basket.MarketId.ShouldBe(shop.Germany.Id);
        line.PresentmentUnitPriceOverride.ShouldBe(90m);
        line.TaxRate.ShouldBe(19m);
        basket.SubTotal.ShouldBe(112.50m);
    }

    private static async Task<LineItem> GetProductLineAsync(MarketPricedShop shop, Guid basketId) =>
        (await shop.LoadAsync(basketId)).LineItems.Single(li => li.LineItemType == LineItemType.Product);
}
