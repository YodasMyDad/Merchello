using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.ProductFeeds.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Tests.TestInfrastructure;
using Merchello.Widgets;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Storefront;

[Collection("Integration Tests")]
public class GoogleAutoDiscountDisplayTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(80, "EUR", 80)]
    [InlineData(130, "EUR", 100)] // the shop's own price is lower
    [InlineData(50, "USD", 40)] // signed in the store's currency, shown in euro
    [InlineData(40, "GBP", 40)] // signed in a third currency
    [InlineData(0, "EUR", 75)] // no signed price: the percentage applies
    [InlineData(80, "SEK", 75)] // no exchange rate
    public async Task Page_ShowsTheLowerOfBothPrices(int signed, string currency, int expected)
    {
        var rates = new Mock<IExchangeRateCache>();
        rates.Setup(r => r.GetRateAsync("GBP", "USD", It.IsAny<CancellationToken>())).ReturnsAsync(1.25m);
        var currencies = fixture.GetService<ICurrencyService>();
        var context = new StorefrontDisplayContext("EUR", "€", 2, 0.8m, "USD", true, "DE", null);
        var price = new ProductDisplayPrice(100m, null, true, 19m, 15.97m, "EUR", "€", 2);

        var signedPrice = await GoogleAutoDiscountDisplay.GetSignedPriceAsync(
            new GoogleAutoDiscountActiveDto { DiscountedPrice = signed, CurrencyCode = currency, DiscountPercentage = 25 },
            price, context, rates.Object, currencies);

        var shown = GoogleAutoDiscountDisplay.GetPrice(price.Amount, signedPrice, 25, "EUR", currencies);
        shown.ShouldBe(expected);
        GoogleAutoDiscountDisplay.GetPercentage(price.Amount, shown).ShouldBe(100 - expected);
    }
}
