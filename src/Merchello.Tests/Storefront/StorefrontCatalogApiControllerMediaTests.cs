using Merchello.Controllers;
using Merchello.Core.Storefront.Dtos.Catalog;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Storefront;

public class StorefrontCatalogApiControllerMediaTests
{
    private static StorefrontCatalogApiController CreateController(Mock<IStorefrontCatalogService> catalogServiceMock)
    {
        var controller = new StorefrontCatalogApiController(catalogServiceMock.Object);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    [Fact]
    public async Task GetProducts_SanitizesUnsafeAndUnresolvableImageUrls_EvenWithoutMediaServices()
    {
        var unresolvableGuid = Guid.NewGuid().ToString();
        var items = new List<CatalogProductSummaryDto>
        {
            new() { Id = Guid.NewGuid(), Name = "Safe", ImageUrl = "/media/1001/safe.jpg" },
            new() { Id = Guid.NewGuid(), Name = "Guid", ImageUrl = unresolvableGuid },
            new() { Id = Guid.NewGuid(), Name = "Xss", ImageUrl = "javascript:alert(1)" },
            new() { Id = Guid.NewGuid(), Name = "Backslash", ImageUrl = @"/\evil.example/a.jpg" },
            new() { Id = Guid.NewGuid(), Name = "ProtocolRel", ImageUrl = "//evil.example/b.jpg" }
        };

        var catalogMock = new Mock<IStorefrontCatalogService>();
        catalogMock
            .Setup(s => s.IsAuthorizedRequestAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        catalogMock
            .Setup(s => s.GetProductsAsync(It.IsAny<CatalogQueryParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CatalogProductPageDto(items, items.Count, 1, 24));

        var controller = CreateController(catalogMock);

        var result = await controller.GetProducts();
        var ok = result.ShouldBeOfType<OkObjectResult>();
        var page = ok.Value.ShouldBeOfType<CatalogProductPageDto>();

        var pageItems = page.Items.ToList();
        pageItems[0].ImageUrl.ShouldBe("/media/1001/safe.jpg");
        pageItems[1].ImageUrl.ShouldBeNull();
        pageItems[2].ImageUrl.ShouldBeNull();
        pageItems[3].ImageUrl.ShouldBeNull();
        pageItems[4].ImageUrl.ShouldBeNull();
    }

    [Fact]
    public async Task GetProduct_FiltersUnsafeAndUnresolvableDetailImages_EvenWithoutMediaServices()
    {
        var detail = new CatalogProductDetailDto
        {
            Id = Guid.NewGuid(),
            Name = "Detail Product",
            RootImages =
            [
                "/media/1001/root.jpg",
                Guid.NewGuid().ToString(),
                "javascript:alert(1)",
                @"/\evil.example/x.jpg"
            ],
            Variants =
            [
                new CatalogProductVariantDto
                {
                    Id = Guid.NewGuid(),
                    Name = "Default",
                    Images =
                    [
                        "https://cdn.example.com/v1.jpg",
                        Guid.NewGuid().ToString(),
                        "//evil.example/v2.jpg"
                    ]
                }
            ]
        };

        var catalogMock = new Mock<IStorefrontCatalogService>();
        catalogMock
            .Setup(s => s.IsAuthorizedRequestAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        catalogMock
            .Setup(s => s.GetProductAsync("detail-product", It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(detail);

        var controller = CreateController(catalogMock);

        var result = await controller.GetProduct("detail-product");
        var ok = result.ShouldBeOfType<OkObjectResult>();
        var dto = ok.Value.ShouldBeOfType<CatalogProductDetailDto>();

        dto.RootImages.ShouldBe(["/media/1001/root.jpg"]);
        dto.Variants.Single().Images.ShouldBe(["https://cdn.example.com/v1.jpg"]);
    }

    [Fact]
    public async Task GetCollectionProducts_ForwardsProductTypeAliasAndProductTypeId()
    {
        var typeId = Guid.NewGuid();
        CatalogQueryParameters? captured = null;

        var catalogMock = new Mock<IStorefrontCatalogService>();
        catalogMock
            .Setup(s => s.IsAuthorizedRequestAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        catalogMock
            .Setup(s => s.GetCollectionProductsAsync("summer", It.IsAny<CatalogQueryParameters>(), It.IsAny<CancellationToken>()))
            .Callback<string, CatalogQueryParameters, CancellationToken>((_, p, _) => captured = p)
            .ReturnsAsync(new CatalogProductPageDto([], 0, 1, 24));

        var controller = CreateController(catalogMock);

        var result = await controller.GetCollectionProducts(
            slug: "summer",
            productTypeId: typeId,
            productTypeAlias: "hoodies");

        result.ShouldBeOfType<OkObjectResult>();
        captured.ShouldNotBeNull();
        captured.ProductTypeId.ShouldBe(typeId);
        captured.ProductTypeAlias.ShouldBe("hoodies");
        captured.SortBy.ShouldBe("default");
    }

    [Fact]
    public async Task GetCollection_ReturnsRichMetadataAndSanitizesUnsafeImageUrl()
    {
        var catalogMock = new Mock<IStorefrontCatalogService>();
        catalogMock
            .Setup(s => s.IsAuthorizedRequestAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        catalogMock
            .Setup(s => s.GetCollectionAsync("summer-sale", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CatalogCollectionDto
            {
                Id = Guid.NewGuid(),
                Name = "Summer Sale",
                Slug = "summer-sale",
                Description = "Warm weather picks",
                ImageUrl = "javascript:alert(1)",
                ProductCount = 4
            });

        var controller = CreateController(catalogMock);

        var result = await controller.GetCollection("summer-sale");
        var ok = result.ShouldBeOfType<OkObjectResult>();
        var dto = ok.Value.ShouldBeOfType<CatalogCollectionDto>();
        dto.Slug.ShouldBe("summer-sale");
        dto.Description.ShouldBe("Warm weather picks");
        dto.ImageUrl.ShouldBeNull();
    }
}
