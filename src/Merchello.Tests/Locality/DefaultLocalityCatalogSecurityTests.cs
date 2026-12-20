using Merchello.Controllers;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.RateLimiting.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Locality;

public class DefaultLocalityCatalogSecurityTests
{
    [Fact]
    public async Task S03_03_DefaultLocalityCatalog_InvalidOrEmptySubdivisionCountries_NeverTouchCache()
    {
        var cacheMock = new Mock<ICacheService>();
        cacheMock
            .Setup(c => c.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<IReadOnlyCollection<SubdivisionInfo>>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns<string, Func<CancellationToken, Task<IReadOnlyCollection<SubdivisionInfo>>>, TimeSpan?, IEnumerable<string>?, CancellationToken>(
                (_, factory, _, _, ct) => factory(ct));

        var catalog = new DefaultLocalityCatalog(cacheMock.Object);

        for (var i = 0; i < 50; i++)
        {
            var flood = await catalog.GetRegionsAsync($"INVALID-FLOOD-{i}");
            flood.ShouldBeEmpty();
        }

        (await catalog.GetRegionsAsync("123")).ShouldBeEmpty();
        (await catalog.GetRegionsAsync("USA")).ShouldBeEmpty();
        (await catalog.GetRegionsAsync("AQ")).ShouldBeEmpty(); // Valid ISO-2 with no static subdivisions

        cacheMock.Verify(
            c => c.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<IReadOnlyCollection<SubdivisionInfo>>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);

        // Valid country with static subdivisions (US) DOES use cache
        var usRegions = await catalog.GetRegionsAsync("us");
        usRegions.ShouldNotBeEmpty();
        cacheMock.Verify(
            c => c.GetOrCreateAsync(
                "merchello:locality:regions:US",
                It.IsAny<Func<CancellationToken, Task<IReadOnlyCollection<SubdivisionInfo>>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task S03_03_StorefrontApiController_GetRegions_RejectsInvalidCountryCodesAndEnforcesRateLimit()
    {
        var locationsMock = new Mock<ILocationsService>();
        var rateLimiterMock = new Mock<IRateLimiter>();
        rateLimiterMock
            .Setup(r => r.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
            .Returns(RateLimitResult.Allowed(1, 120));

        var controller = new StorefrontApiController(
            Mock.Of<ICheckoutService>(),
            Mock.Of<ICheckoutDiscountService>(),
            Mock.Of<IStorefrontContextService>(),
            Mock.Of<IProductService>(),
            locationsMock.Object,
            Mock.Of<ICurrencyService>(),
            Mock.Of<IStorefrontDtoMapper>(),
            Options.Create(new MerchelloSettings()),
            rateLimiter: rateLimiterMock.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var invalidResult = await controller.GetRegions("INVALID-FLOOD-1", CancellationToken.None);
        invalidResult.ShouldBeOfType<BadRequestObjectResult>();
        locationsMock.Verify(
            l => l.GetAvailableRegionsAsync(It.IsAny<Core.Warehouses.Services.Parameters.GetAvailableRegionsParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // When rate limited, returns 429 TooManyRequests
        rateLimiterMock
            .Setup(r => r.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
            .Returns(RateLimitResult.RateLimited(121, 120, TimeSpan.FromSeconds(30)));

        var throttledResult = await controller.GetRegions("US", CancellationToken.None);
        var statusResult = throttledResult.ShouldBeOfType<ObjectResult>();
        statusResult.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
    }

    [Fact]
    public async Task S03_03_TaxService_GetApplicableRateAsync_InvalidCountryCode_NeverTouchesCache()
    {
        var cacheMock = new Mock<ICacheService>();
        var taxService = new TaxService(
            Mock.Of<IEFCoreScopeProvider<MerchelloDbContext>>(),
            Mock.Of<IMerchelloNotificationPublisher>(),
            new TaxGroupFactory(),
            cacheMock.Object,
            NullLogger<TaxService>.Instance);

        var rate = await taxService.GetApplicableRateAsync(Guid.NewGuid(), "INVALID-FLOOD-99", null, CancellationToken.None);
        rate.ShouldBe(0m);

        cacheMock.Verify(
            c => c.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<decimal>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
