using System.Net;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Dtos;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Security;

/// <summary>
/// SF-5: the fresh-basket-creation flood limiter must key on whether a basket actually resolves,
/// not on the mere presence of a (possibly junk) basket cookie.
/// </summary>
public class PostAuditStorefrontBasketRateLimitTests
{
    [Fact]
    public async Task SF5_AddToBasket_WithUnresolvableBasketCookie_RateLimitsFreshBasketCreationByIp()
    {
        using var limiter = new AtomicRateLimiter();
        var controller = CreateController(limiter, resolvedBasket: null, clientIp: "203.0.113.91", basketCookieValue: "x");

        for (var i = 0; i < 60; i++)
        {
            var res = await controller.AddToBasket(new AddToBasketDto { ProductId = Guid.NewGuid(), Quantity = 1 }, CancellationToken.None);
            res.ShouldBeOfType<BadRequestObjectResult>();
        }

        // 61st request carrying a junk basket cookie still creates a fresh basket and MUST be throttled
        var throttled = await controller.AddToBasket(new AddToBasketDto { ProductId = Guid.NewGuid(), Quantity = 1 }, CancellationToken.None);
        var throttledResult = throttled.ShouldBeOfType<ObjectResult>();
        throttledResult.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
    }

    [Fact]
    public async Task SF5_AddToBasket_WithResolvableBasket_IsNeverRateLimitedAsFreshBasketCreation()
    {
        using var limiter = new AtomicRateLimiter();
        var existingBasket = new Basket { Id = Guid.NewGuid() };
        var controller = CreateController(limiter, existingBasket, clientIp: "203.0.113.92", basketCookieValue: existingBasket.Id.ToString());

        for (var i = 0; i < 75; i++)
        {
            var res = await controller.AddToBasket(new AddToBasketDto { ProductId = Guid.NewGuid(), Quantity = 1 }, CancellationToken.None);
            res.ShouldBeOfType<BadRequestObjectResult>();
        }
    }

    private static StorefrontApiController CreateController(
        AtomicRateLimiter limiter,
        Basket? resolvedBasket,
        string clientIp,
        string basketCookieValue)
    {
        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(resolvedBasket);
        checkoutServiceMock
            .Setup(c => c.AddProductWithAddonsAsync(It.IsAny<AddProductWithAddonsParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AddProductWithAddonsResult.Failed("Not found"));

        var storefrontContextMock = new Mock<IStorefrontContextService>();
        storefrontContextMock
            .Setup(s => s.GetDisplayContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontDisplayContext("USD", "$", 2, 1m, "USD", false, "US", null));

        var mapperMock = new Mock<IStorefrontDtoMapper>();
        mapperMock
            .Setup(m => m.MapBasketOperationResult(
                It.IsAny<bool>(),
                It.IsAny<string?>(),
                It.IsAny<Basket?>(),
                It.IsAny<string>(),
                It.IsAny<StorefrontDisplayContext>()))
            .Returns((bool ok, string? msg, Basket? _, string _, StorefrontDisplayContext _) =>
                new BasketOperationResultDto { Success = ok, Message = msg });

        var controller = new StorefrontApiController(
            checkoutServiceMock.Object,
            Mock.Of<ICheckoutDiscountService>(),
            storefrontContextMock.Object,
            Mock.Of<IProductService>(),
            Mock.Of<ILocationsService>(),
            Mock.Of<ICurrencyService>(),
            mapperMock.Object,
            Options.Create(new MerchelloSettings()),
            rateLimiter: limiter);

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse(clientIp);
        httpContext.Request.Headers.Cookie = $"{Constants.Cookies.BasketId}={basketCookieValue}";
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }
}
