using System.Net;
using Merchello.Controllers;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.RateLimiting.Models;
using Merchello.Core.Storefront.Dtos.Catalog;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Storefront;

public class StorefrontCatalogApiControllerRateLimitTests
{
    private static StorefrontCatalogApiController CreateController(
        Mock<IStorefrontCatalogService> catalogServiceMock,
        Mock<IRateLimiter> rateLimiterMock,
        string remoteIp = "203.0.113.10")
    {
        var controller = new StorefrontCatalogApiController(
            catalogServiceMock.Object,
            rateLimiterMock.Object);

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    [Fact]
    public async Task AllPublicCatalogEndpoints_WhenRateLimiterRejects_Return429AndRetryAfterWithoutCallingService()
    {
        var catalogMock = new Mock<IStorefrontCatalogService>(MockBehavior.Strict);
        var rateLimiterMock = new Mock<IRateLimiter>();
        rateLimiterMock
            .Setup(r => r.TryAcquire(
                It.Is<string>(k => k == "storefront-catalog:203.0.113.10"),
                It.IsAny<int>(),
                It.IsAny<TimeSpan>()))
            .Returns(RateLimitResult.RateLimited(121, 120, TimeSpan.FromSeconds(42)));

        var controller = CreateController(catalogMock, rateLimiterMock);

        IActionResult[] results =
        [
            await controller.GetProducts(),
            await controller.GetProduct("my-product"),
            await controller.GetCollections(),
            await controller.GetCollectionProducts("summer"),
            await controller.GetProductTypes(),
            await controller.GetFilters(),
            await controller.Search(q: "shirt"),
            await controller.Suggest(q: "sh")
        ];

        foreach (var result in results)
        {
            var objectResult = result.ShouldBeOfType<ObjectResult>();
            objectResult.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
        }

        controller.Response.Headers.RetryAfter.ToString().ShouldBe("42");
        catalogMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetProducts_WhenRateLimiterAllows_Returns200FromCatalogService()
    {
        var catalogMock = new Mock<IStorefrontCatalogService>();
        catalogMock
            .Setup(s => s.IsAuthorizedRequestAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        catalogMock
            .Setup(s => s.GetProductsAsync(It.IsAny<CatalogQueryParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CatalogProductPageDto([], 0, 1, 24));

        var rateLimiterMock = new Mock<IRateLimiter>();
        rateLimiterMock
            .Setup(r => r.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
            .Returns(RateLimitResult.Allowed(1, 120));

        var controller = CreateController(catalogMock, rateLimiterMock);

        var result = await controller.GetProducts();

        var ok = result.ShouldBeOfType<OkObjectResult>();
        ok.StatusCode.ShouldBe(StatusCodes.Status200OK);
        catalogMock.Verify(
            s => s.GetProductsAsync(It.IsAny<CatalogQueryParameters>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }
}
