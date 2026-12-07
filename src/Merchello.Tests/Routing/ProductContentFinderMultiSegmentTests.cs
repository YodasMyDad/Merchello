using System.Runtime.CompilerServices;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Factories;
using Merchello.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Routing;
using Xunit;

namespace Merchello.Tests.Routing;

public class ProductContentFinderMultiSegmentTests
{
    [Theory]
    [InlineData("/products/black-belt-ryujin", "products/black-belt-ryujin")]
    [InlineData("/black-belt-ryujin", "black-belt-ryujin")]
    public async Task TryFindContent_ResolvesFullPathBeforeSplittingVariantSegment(string requestPath, string expectedLookup)
    {
        var productServiceMock = new Mock<IProductService>();
        productServiceMock
            .Setup(s => s.GetByRootUrlAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProductRoot?)null);

        var requestMock = new Mock<IPublishedRequestBuilder>();
        requestMock.SetupGet(r => r.AbsolutePathDecoded).Returns(requestPath);

        var finder = CreateFinder(productServiceMock.Object);
        var found = await finder.TryFindContent(requestMock.Object);

        found.ShouldBeFalse();
        productServiceMock.Verify(s => s.GetByRootUrlAsync(expectedLookup, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TryFindContent_ForMultiSegmentVariantUrl_ChecksFullPathThenSplitsOnLastSlash()
    {
        var lookedUpUrls = new List<string>();
        var productServiceMock = new Mock<IProductService>();
        productServiceMock
            .Setup(s => s.GetByRootUrlAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((url, _) => lookedUpUrls.Add(url))
            .ReturnsAsync((ProductRoot?)null);

        var requestMock = new Mock<IPublishedRequestBuilder>();
        requestMock.SetupGet(r => r.AbsolutePathDecoded).Returns("/products/black-belt-ryujin/a2");

        var finder = CreateFinder(productServiceMock.Object);
        await finder.TryFindContent(requestMock.Object);

        lookedUpUrls.ShouldBe(["products/black-belt-ryujin/a2", "products/black-belt-ryujin"]);
    }

    private static ProductContentFinder CreateFinder(IProductService productService)
    {
        var dummyFactory = (MerchelloPublishedElementFactory)RuntimeHelpers.GetUninitializedObject(typeof(MerchelloPublishedElementFactory));
        var spMock = new Mock<IServiceProvider>();
        spMock.Setup(sp => sp.GetService(typeof(IProductService))).Returns(productService);
        spMock.Setup(sp => sp.GetService(typeof(MerchelloPublishedElementFactory))).Returns(dummyFactory);

        var scopeMock = new Mock<IServiceScope>();
        scopeMock.SetupGet(s => s.ServiceProvider).Returns(spMock.Object);

        var scopeFactoryMock = new Mock<IServiceScopeFactory>();
        scopeFactoryMock.Setup(f => f.CreateScope()).Returns(scopeMock.Object);

        return new ProductContentFinder(scopeFactoryMock.Object, NullLogger<ProductContentFinder>.Instance);
    }
}
