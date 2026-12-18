using System.Runtime.CompilerServices;
using Merchello.Controllers;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Seo.Models;
using Merchello.Core.Seo.Services.Interfaces;
using Merchello.Core.Seo.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Factories;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Routing;
using Xunit;

namespace Merchello.Tests.Seo;

public class ProductContentFinderRedirectTests
{
    [Fact]
    public async Task UrlRedirectContentFinder_Executes301RedirectPreservingPrefixEscapingAndQueryString()
    {
        var redirectServiceMock = new Mock<IUrlRedirectService>();
        redirectServiceMock
            .Setup(r => r.ResolveRedirectAsync(
                It.Is<ResolveUrlRedirectParameters>(p => p.Path == "/old-coat"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedUrlRedirect { TargetPath = "/ny-blå-frakke", StatusCode = 301 });

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Host = new HostString("shop.example.com");
        httpContext.Request.QueryString = new QueryString("?utm_source=google&color=blue");

        var httpContextAccessorMock = new Mock<IHttpContextAccessor>();
        httpContextAccessorMock.SetupGet(a => a.HttpContext).Returns(httpContext);

        var ukStore = new MerchelloStore
        {
            Id = Guid.NewGuid(),
            StoreKey = "uk",
            IsDefault = false,
            Domains =
            [
                new MerchelloStoreDomain { Hostname = "shop.example.com", PathPrefix = "/uk", IsPrimary = true }
            ]
        };
        var multiStoreServiceMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreServiceMock
            .Setup(m => m.ResolveStoreAsync(null, null, "shop.example.com", "/uk/old-coat", It.IsAny<CancellationToken>()))
            .ReturnsAsync((ukStore, true));

        var requestMock = new Mock<IPublishedRequestBuilder>();
        requestMock.SetupGet(r => r.AbsolutePathDecoded).Returns("/uk/old-coat");

        var finder = CreateRedirectFinder(
            redirectServiceMock.Object,
            httpContextAccessorMock.Object,
            multiStoreServiceMock.Object);
        var handled = await finder.TryFindContent(requestMock.Object);

        handled.ShouldBeTrue();
        requestMock.Verify(
            r => r.SetRedirectPermanent("/uk/ny-bl%C3%A5-frakke?utm_source=google&color=blue"),
            Times.Once);
        requestMock.Verify(r => r.SetRedirect(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task UrlRedirectContentFinder_When302RedirectMatches_CallsSetRedirectWith302()
    {
        var redirectServiceMock = new Mock<IUrlRedirectService>();
        redirectServiceMock
            .Setup(r => r.ResolveRedirectAsync(It.IsAny<ResolveUrlRedirectParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedUrlRedirect { TargetPath = "/promo-new", StatusCode = 302 });

        var requestMock = new Mock<IPublishedRequestBuilder>();
        requestMock.SetupGet(r => r.AbsolutePathDecoded).Returns("/promo-old");

        var finder = CreateRedirectFinder(redirectServiceMock.Object);
        var handled = await finder.TryFindContent(requestMock.Object);

        handled.ShouldBeTrue();
        requestMock.Verify(r => r.SetRedirect("/promo-new", 302), Times.Once);
        requestMock.Verify(r => r.SetRedirectPermanent(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ProductContentFinder_WhenNoProductMatches_ReturnsFalseSoCheckoutAndAliasesRunBeforeRedirects()
    {
        var productServiceMock = new Mock<IProductService>();
        productServiceMock
            .Setup(s => s.GetByRootUrlAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProductRoot?)null);

        var redirectServiceMock = new Mock<IUrlRedirectService>();
        redirectServiceMock
            .Setup(r => r.ResolveRedirectAsync(It.IsAny<ResolveUrlRedirectParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedUrlRedirect { TargetPath = "/somewhere-else", StatusCode = 301 });

        var requestMock = new Mock<IPublishedRequestBuilder>();
        requestMock.SetupGet(r => r.AbsolutePathDecoded).Returns("/custom-alias");

        var finder = CreateProductFinder(productServiceMock.Object, redirectServiceMock.Object);
        var handled = await finder.TryFindContent(requestMock.Object);

        handled.ShouldBeFalse();
        redirectServiceMock.Verify(
            r => r.ResolveRedirectAsync(It.IsAny<ResolveUrlRedirectParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);
        requestMock.Verify(r => r.SetRedirectPermanent(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ProductContentFinder_WhenLiveProductMatches_DoesNotConsultRedirects()
    {
        var liveProduct = new ProductRoot
        {
            Id = Guid.NewGuid(),
            RootName = "Live Coat",
            RootUrl = "live-coat",
            Status = ProductStatus.Active,
            Products =
            [
                new Product
                {
                    Id = Guid.NewGuid(),
                    Name = "Live Coat",
                    Sku = "COAT-1",
                    Default = true,
                    AvailableForPurchase = true
                }
            ]
        };

        var productServiceMock = new Mock<IProductService>();
        productServiceMock
            .Setup(s => s.GetByRootUrlAsync("live-coat", It.IsAny<CancellationToken>()))
            .ReturnsAsync(liveProduct);

        var redirectServiceMock = new Mock<IUrlRedirectService>();
        redirectServiceMock
            .Setup(r => r.ResolveRedirectAsync(It.IsAny<ResolveUrlRedirectParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedUrlRedirect { TargetPath = "/somewhere-else", StatusCode = 301 });

        var requestMock = new Mock<IPublishedRequestBuilder>();
        requestMock.SetupGet(r => r.AbsolutePathDecoded).Returns("/live-coat");

        var finder = CreateProductFinder(productServiceMock.Object, redirectServiceMock.Object);

        // Factory is uninitialized, so reaching factory creation proves the live product won;
        // verify redirect service was NEVER called before live product resolution.
        try
        {
            await finder.TryFindContent(requestMock.Object);
        }
        catch (NullReferenceException)
        {
            // Expected from uninitialized MerchelloPublishedElementFactory in pure unit test
        }

        redirectServiceMock.Verify(
            r => r.ResolveRedirectAsync(It.IsAny<ResolveUrlRedirectParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);
        requestMock.Verify(r => r.SetRedirectPermanent(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ProductSitemapController_ReturnsXmlWithETagAnd304OnMatchingIfNoneMatch()
    {
        var xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\" />";
        var sitemapResult = new ProductSitemapResult
        {
            Xml = xml,
            ETag = "\"abc123\"",
            LastModifiedUtc = DateTime.UtcNow,
            IsSitemapIndex = false,
            UrlCount = 1,
            TotalPages = 1
        };

        var sitemapServiceMock = new Mock<IProductSitemapService>();
        sitemapServiceMock
            .Setup(s => s.GetSitemapAsync(It.IsAny<GetProductSitemapParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(sitemapResult);

        var controller = new ProductSitemapController(sitemapServiceMock.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("shop.example.com");

        var firstResponse = await controller.GetProductSitemap(CancellationToken.None);
        var contentResult = firstResponse.ShouldBeOfType<ContentResult>();
        (contentResult.StatusCode is null or StatusCodes.Status200OK).ShouldBeTrue();
        contentResult.ContentType.ShouldBe("application/xml; charset=utf-8");
        contentResult.Content.ShouldBe(xml);
        controller.Response.Headers.ETag.ToString().ShouldBe("\"abc123\"");
        controller.Response.Headers.CacheControl.ToString().ShouldContain("max-age=300");

        // Second request with matching If-None-Match returns 304 Not Modified
        controller.HttpContext.Request.Headers.IfNoneMatch = "\"abc123\"";
        var cachedResponse = await controller.GetProductSitemap(CancellationToken.None);
        var statusResult = cachedResponse.ShouldBeOfType<StatusCodeResult>();
        statusResult.StatusCode.ShouldBe(StatusCodes.Status304NotModified);
    }

    [Fact]
    public async Task ProductSitemapController_MismatchedStorePrefix_Returns404WithoutCallingService()
    {
        var sitemapServiceMock = new Mock<IProductSitemapService>();
        var controller = new ProductSitemapController(sitemapServiceMock.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
        controller.HttpContext.Items[StoreRoutingHelper.StashedPathPrefixItemKey] = "/uk";

        var result = await controller.GetStorePrefixedProductSitemap("bogus-prefix", CancellationToken.None);

        result.ShouldBeOfType<NotFoundResult>();
        sitemapServiceMock.Verify(
            s => s.GetSitemapAsync(It.IsAny<GetProductSitemapParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ProductSitemapController_SupportsHeadAndIfModifiedSince304()
    {
        var lastMod = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\" />";
        var sitemapServiceMock = new Mock<IProductSitemapService>();
        sitemapServiceMock
            .Setup(s => s.GetSitemapAsync(It.IsAny<GetProductSitemapParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductSitemapResult
            {
                Xml = xml,
                ETag = "\"etag-head\"",
                LastModifiedUtc = lastMod,
                IsSitemapIndex = false,
                UrlCount = 1,
                TotalPages = 1
            });

        var controller = new ProductSitemapController(sitemapServiceMock.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Request.Method = HttpMethods.Head;
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("shop.example.com");

        var headResult = await controller.GetProductSitemap(CancellationToken.None);
        headResult.ShouldBeOfType<EmptyResult>();
        controller.Response.Headers.ETag.ToString().ShouldBe("\"etag-head\"");
        controller.Response.ContentLength.ShouldBe(System.Text.Encoding.UTF8.GetByteCount(xml));

        // If-Modified-Since >= LastModified returns 304 Not Modified
        controller.HttpContext.Request.Method = HttpMethods.Get;
        controller.HttpContext.Request.Headers.IfModifiedSince = lastMod.ToString("R");
        var notModified = await controller.GetProductSitemap(CancellationToken.None);
        notModified.ShouldBeOfType<StatusCodeResult>().StatusCode.ShouldBe(StatusCodes.Status304NotModified);
    }

    private static ProductContentFinder CreateProductFinder(
        IProductService productService,
        IUrlRedirectService redirectService,
        IHttpContextAccessor? httpContextAccessor = null,
        IMerchelloMultiStoreService? multiStoreService = null)
    {
        var dummyFactory = (MerchelloPublishedElementFactory)RuntimeHelpers.GetUninitializedObject(typeof(MerchelloPublishedElementFactory));
        var spMock = new Mock<IServiceProvider>();
        spMock.Setup(sp => sp.GetService(typeof(IProductService))).Returns(productService);
        spMock.Setup(sp => sp.GetService(typeof(IUrlRedirectService))).Returns(redirectService);
        spMock.Setup(sp => sp.GetService(typeof(MerchelloPublishedElementFactory))).Returns(dummyFactory);
        if (multiStoreService != null)
        {
            spMock.Setup(sp => sp.GetService(typeof(IMerchelloMultiStoreService))).Returns(multiStoreService);
        }

        var scopeMock = new Mock<IServiceScope>();
        scopeMock.SetupGet(s => s.ServiceProvider).Returns(spMock.Object);

        var scopeFactoryMock = new Mock<IServiceScopeFactory>();
        scopeFactoryMock.Setup(f => f.CreateScope()).Returns(scopeMock.Object);

        return new ProductContentFinder(
            scopeFactoryMock.Object,
            NullLogger<ProductContentFinder>.Instance,
            httpContextAccessor);
    }

    private static UrlRedirectContentFinder CreateRedirectFinder(
        IUrlRedirectService redirectService,
        IHttpContextAccessor? httpContextAccessor = null,
        IMerchelloMultiStoreService? multiStoreService = null)
    {
        var spMock = new Mock<IServiceProvider>();
        spMock.Setup(sp => sp.GetService(typeof(IUrlRedirectService))).Returns(redirectService);
        if (multiStoreService != null)
        {
            spMock.Setup(sp => sp.GetService(typeof(IMerchelloMultiStoreService))).Returns(multiStoreService);
        }

        var scopeMock = new Mock<IServiceScope>();
        scopeMock.SetupGet(s => s.ServiceProvider).Returns(spMock.Object);

        var scopeFactoryMock = new Mock<IServiceScopeFactory>();
        scopeFactoryMock.Setup(f => f.CreateScope()).Returns(scopeMock.Object);

        return new UrlRedirectContentFinder(
            scopeFactoryMock.Object,
            NullLogger<UrlRedirectContentFinder>.Instance,
            httpContextAccessor);
    }
}
