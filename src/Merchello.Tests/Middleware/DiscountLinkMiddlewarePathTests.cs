using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticAssets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Middleware;

/// <summary>
/// <c>?discount=CODE</c> works on every page of the shop, also when its address only begins like a reserved one.
/// </summary>
public class DiscountLinkMiddlewarePathTests
{
    private readonly Mock<IPendingDiscountCodeService> _pendingCodes = new();

    public DiscountLinkMiddlewarePathTests() =>
        _pendingCodes.Setup(p => p.SetPendingCode("SAVE10")).Returns(true);

    [Theory]
    [InlineData("/media-stand")]
    [InlineData("/media-stand/oak")]
    [InlineData("/merchello-mugs")]
    [InlineData("/umbraco-hoodie")]
    [InlineData("/app_plugins-guide")]
    [InlineData("/.well-knownish")]
    [InlineData("/sitemap-products-poster")]
    [InlineData("/apiary")]
    [InlineData("/")]
    public async Task PageWhoseAddressOnlyLooksReserved_TakesTheCode(string path)
    {
        var context = CreateContext(path);

        var reachedNext = await RunAsync(context);

        reachedNext.ShouldBeFalse();
        context.Response.StatusCode.ShouldBe(StatusCodes.Status302Found);
        context.Response.Headers.Location.ToString().ShouldBe(path + "?size=10");
        _pendingCodes.Verify(p => p.SetPendingCode("SAVE10"), Times.Once);
    }

    [Theory]
    [InlineData("/umbraco")]
    [InlineData("/umbraco/section/merchello")]
    [InlineData("/Umbraco/api/v1/orders")]
    [InlineData("/api/merchello/storefront/products")]
    [InlineData("/App_Plugins/Merchello/js/checkout/checkout-app.js")]
    [InlineData("/media/abc123/boots.jpg")]
    [InlineData("/media/abc123/manual.pdf")]
    [InlineData("/css/site.css")]
    [InlineData("/merchello")]
    [InlineData("/merchello/mcp")]
    [InlineData("/.well-known/ucp")]
    [InlineData("/sitemap-products.xml")]
    [InlineData("/sitemap-products-2.xml")]
    [InlineData("/uk/sitemap-products.xml")]
    [InlineData("/discount/SAVE10")]
    public async Task ReservedAddressOrFile_IsLeftAlone(string path)
    {
        var context = CreateContext(path);

        var reachedNext = await RunAsync(context);

        reachedNext.ShouldBeTrue();
        _pendingCodes.Verify(p => p.SetPendingCode(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task PageBelowMediaThatTheSiteServes_TakesTheCode()
    {
        var context = CreateContext("/media/press");
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(), "Umbraco page"));

        (await RunAsync(context)).ShouldBeFalse();

        _pendingCodes.Verify(p => p.SetPendingCode("SAVE10"), Times.Once);
    }

    [Fact]
    public async Task FileServedThroughAnEndpoint_IsLeftAlone()
    {
        var context = CreateContext("/theme/boots");
        var descriptor = new StaticAssetDescriptor { Route = "theme/boots", AssetPath = "theme/boots" };
        context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(descriptor), "Static asset"));

        (await RunAsync(context)).ShouldBeTrue();

        _pendingCodes.Verify(p => p.SetPendingCode(It.IsAny<string>()), Times.Never);
    }

    private DefaultHttpContext CreateContext(string path)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton(_pendingCodes.Object)
                .BuildServiceProvider()
        };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        context.Request.QueryString = new QueryString("?discount=SAVE10&size=10");
        return context;
    }

    private static async Task<bool> RunAsync(HttpContext context)
    {
        var reachedNext = false;
        var middleware = new DiscountLinkMiddleware(
            _ =>
            {
                reachedNext = true;
                return Task.CompletedTask;
            },
            NullLogger<DiscountLinkMiddleware>.Instance);

        await middleware.InvokeAsync(context);
        return reachedNext;
    }
}
