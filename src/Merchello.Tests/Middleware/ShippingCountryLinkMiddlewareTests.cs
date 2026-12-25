using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Middleware;

public class ShippingCountryLinkMiddlewareTests
{
    [Theory]
    [InlineData("GET", "/products/lamp", "?shippingCountry=DE", null, true)]
    [InlineData("GET", "/products/lamp", "?shippingCountry=de", null, true)]
    [InlineData("GET", "/products/lamp", "?shippingCountry=US", null, false)] // no delivery there
    [InlineData("GET", "/products/lamp", "?shippingCountry=Germany", null, false)]
    [InlineData("GET", "/products/lamp", "", null, false)]
    [InlineData("POST", "/products/lamp", "?shippingCountry=DE", null, false)]
    [InlineData("GET", "/umbraco/api/x", "?shippingCountry=DE", null, false)]
    [InlineData("GET", "/Umbraco", "?shippingCountry=DE", null, false)]
    [InlineData("GET", "/media/lamp.jpg", "?shippingCountry=DE", null, false)]
    [InlineData("GET", "/api/v1/storefront/basket", "?shippingCountry=DE", null, false)]
    [InlineData("GET", "/sitemap-products.xml", "?shippingCountry=DE", null, false)]
    // Product addresses that only begin like a system path
    [InlineData("GET", "/media-cabinet", "?shippingCountry=DE", null, true)]
    [InlineData("GET", "/merchello-mug", "?shippingCountry=DE", null, true)]
    [InlineData("GET", "/umbraco-t-shirt", "?shippingCountry=DE", null, true)]
    [InlineData("GET", "/products/lamp", "?shippingCountry=DE", "Merchello.ShippingCountry=GB", false)] // the shopper chose
    [InlineData("GET", "/products/lamp", "?shippingCountry=DE", "MerchBasketId=x", false)] // the basket has its own country
    public async Task Link_SetsTheCountryOfANewVisitorOnly(string method, string path, string query, string? cookie, bool expected)
    {
        var context = CreateContext(out var storefront);
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);
        context.Request.Headers.Cookie = cookie;
        var isPageShown = false;

        await new ShippingCountryLinkMiddleware(_ => { isPageShown = true; return Task.CompletedTask; }, NullLogger<ShippingCountryLinkMiddleware>.Instance)
            .InvokeAsync(context);

        isPageShown.ShouldBeTrue();
        storefront.Verify(s => s.SetShippingCountry("DE", null, "EUR"), expected ? Times.Once() : Times.Never());
        storefront.Verify(s => s.SetShippingCountry(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()), expected ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task Link_ThatFails_StillShowsThePage()
    {
        var context = CreateContext(out var storefront);
        context.Request.Method = "GET";
        context.Request.QueryString = new QueryString("?shippingCountry=DE");
        storefront.Setup(s => s.ResolveCurrencyForCountryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException());
        var isPageShown = false;

        await new ShippingCountryLinkMiddleware(_ => { isPageShown = true; return Task.CompletedTask; }, NullLogger<ShippingCountryLinkMiddleware>.Instance)
            .InvokeAsync(context);

        isPageShown.ShouldBeTrue();
    }

    private static DefaultHttpContext CreateContext(out Mock<IStorefrontContextService> storefront)
    {
        storefront = new Mock<IStorefrontContextService>();
        storefront.Setup(s => s.ResolveCurrencyForCountryAsync("DE", It.IsAny<CancellationToken>())).ReturnsAsync(new StorefrontCurrency("EUR", "€", 2));
        var locations = new Mock<ILocationsService>();
        locations
            .Setup(l => l.GetAvailableCountriesAsync(It.IsAny<GetAvailableCountriesParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CountryAvailability("DE", "Germany"), new CountryAvailability("GB", "United Kingdom")]);
        return new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton(storefront.Object)
                .AddSingleton(locations.Object)
                .BuildServiceProvider()
        };
    }
}
