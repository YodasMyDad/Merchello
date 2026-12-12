using Merchello.Controllers;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Web;
using Umbraco.Cms.Web.Common.Routing;
using Xunit;

namespace Merchello.Tests.Products;

/// <summary>
/// Post-audit regression for API-02: the product view alias path-traversal guard must not reject legitimate view
/// file names (dots, spaces) that <c>GetAvailableViews()</c> offers, and must not bypass integrator overrides of
/// <c>MerchelloProductController.ResolveViewPath</c>.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditProductViewAliasTests(ServiceTestFixture fixture)
{
    private readonly ServiceTestFixture _fixture = fixture;

    public static TheoryData<string> LegitimateViewAliases =>
    [
        "Default",
        "Custom_Product-01",
        "Product.Gallery",
        "Gift Card",
        "Product.Gallery.v2",
        new string('a', 200)
    ];

    private static readonly string[] UnsafeAliasValues =
    [
        "../Secret",
        "..\\x",
        "a/b",
        "a\\b",
        "~/Views/x",
        "~Gallery",
        "C:Gallery",
        "a..b",
        "..",
        "Gallery\u0000",
        "Gal\nlery",
        "Gal\tlery",
        "Gallery\u007f",
        new string('a', 201)
    ];

    public static TheoryData<string> UnsafeViewAliases => new(UnsafeAliasValues);

    [Theory]
    [MemberData(nameof(LegitimateViewAliases))]
    public void API02_SharedValidator_AcceptsLegitimateViewFileNames(string alias)
    {
        ProductInputValidation.IsValidViewAlias(alias).ShouldBeTrue();
        MerchelloProductController.IsValidViewAlias(alias).ShouldBeTrue();
    }

    [Theory]
    [MemberData(nameof(UnsafeViewAliases))]
    public void API02_SharedValidator_RejectsTraversalAndUnsafeAliases(string alias)
    {
        ProductInputValidation.IsValidViewAlias(alias).ShouldBeFalse();
        MerchelloProductController.IsValidViewAlias(alias).ShouldBeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void API02_SharedValidator_RejectsBlankAliases(string? alias)
    {
        ProductInputValidation.IsValidViewAlias(alias).ShouldBeFalse();
    }

    [Theory]
    [InlineData("Product.Gallery")]
    [InlineData("Gift Card")]
    public async Task API02_UpdateProductRoot_SavesLegitimateViewFileNames(string alias)
    {
        _fixture.ResetDatabase();
        var rootId = await CreateProductRootAsync();

        var result = await _fixture.GetService<IProductService>().UpdateProductRoot(
            rootId,
            new UpdateProductRootDto { ViewAlias = alias });

        result.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.RootProducts.AsNoTracking().SingleAsync(r => r.Id == rootId)).ViewAlias.ShouldBe(alias);
    }

    [Fact]
    public async Task API02_UpdateProductRoot_RejectsTraversalAndUnsafeAliases()
    {
        _fixture.ResetDatabase();
        var rootId = await CreateProductRootAsync();
        var productService = _fixture.GetService<IProductService>();

        foreach (var alias in UnsafeAliasValues)
        {
            var result = await productService.UpdateProductRoot(rootId, new UpdateProductRootDto { ViewAlias = alias });

            result.Success.ShouldBeFalse($"alias '{alias}' must be rejected");
        }

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.RootProducts.AsNoTracking().SingleAsync(r => r.Id == rootId)).ViewAlias.ShouldBeNull();
    }

    [Theory]
    [InlineData("Product.Gallery", "~/Views/Products/Product.Gallery.cshtml")]
    [InlineData("Gift Card", "~/Views/Products/Gift Card.cshtml")]
    [InlineData("  Gallery  ", "~/Views/Products/Gallery.cshtml")]
    [InlineData(null, "~/Views/Products/Default.cshtml")]
    public void API02_Index_RendersLegitimateViewFileNames(string? alias, string expectedViewPath)
    {
        var viewEngine = CreateViewEngine(expectedViewPath);
        var controller = WithCurrentProduct(
            new MerchelloProductController(
                NullLogger<MerchelloProductController>.Instance,
                viewEngine.Object,
                Mock.Of<IUmbracoContextAccessor>()),
            alias);

        var result = controller.Index();

        result.ShouldBeOfType<ViewResult>().ViewName.ShouldBe(expectedViewPath);
    }

    [Theory]
    [MemberData(nameof(UnsafeViewAliases))]
    public void API02_Index_BaseResolverNeverProbesAViewForAnUnsafeAlias(string alias)
    {
        var viewEngine = new Mock<ICompositeViewEngine>();
        var controller = WithCurrentProduct(
            new MerchelloProductController(
                NullLogger<MerchelloProductController>.Instance,
                viewEngine.Object,
                Mock.Of<IUmbracoContextAccessor>()),
            alias);

        var result = controller.Index();

        result.ShouldBeOfType<NotFoundResult>();
        viewEngine.Verify(
            v => v.GetView(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<bool>()),
            Times.Never);
    }

    [Fact]
    public void API02_Index_HonoursIntegratorOverrideOfResolveViewPath()
    {
        const string themedPath = "~/Views/Themes/dark/Gallery.cshtml";
        var viewEngine = CreateViewEngine(themedPath);
        var controller = WithCurrentProduct(
            new ThemedProductController(
                NullLogger<MerchelloProductController>.Instance,
                viewEngine.Object,
                Mock.Of<IUmbracoContextAccessor>()),
            "dark/Gallery");

        var result = controller.Index();

        controller.ResolveViewPathCalls.ShouldBe(1);
        result.ShouldBeOfType<ViewResult>().ViewName.ShouldBe(themedPath);
    }

    private async Task<Guid> CreateProductRootAsync()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var root = dataBuilder.CreateProductRoot("View Alias Tee");
        dataBuilder.CreateProduct("View Alias Tee", root, price: 20m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return root.Id;
    }

    private static Mock<ICompositeViewEngine> CreateViewEngine(string existingViewPath)
    {
        var viewEngine = new Mock<ICompositeViewEngine>();
        viewEngine
            .Setup(v => v.GetView(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Returns((string? _, string viewPath, bool _) => string.Equals(viewPath, existingViewPath, StringComparison.Ordinal)
                ? ViewEngineResult.Found(viewPath, Mock.Of<IView>())
                : ViewEngineResult.NotFound(viewPath, [viewPath]));
        return viewEngine;
    }

    private static TController WithCurrentProduct<TController>(TController controller, string? viewAlias)
        where TController : MerchelloProductController
    {
        var product = new MerchelloPublishedProduct(
            new ProductRoot { Id = Guid.NewGuid(), RootName = "View Alias Tee", ViewAlias = viewAlias },
            viewModel: null!);

        var publishedRequest = new Mock<IPublishedRequest>();
        publishedRequest.SetupGet(r => r.PublishedContent).Returns(product);

        var httpContext = new DefaultHttpContext();
        httpContext.Features.Set(new UmbracoRouteValues(publishedRequest.Object, new ControllerActionDescriptor()));
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private sealed class ThemedProductController(
        ILogger<MerchelloProductController> logger,
        ICompositeViewEngine compositeViewEngine,
        IUmbracoContextAccessor umbracoContextAccessor)
        : MerchelloProductController(logger, compositeViewEngine, umbracoContextAccessor)
    {
        public int ResolveViewPathCalls { get; private set; }

        protected override string ResolveViewPath(MerchelloPublishedProduct product)
        {
            ResolveViewPathCalls++;
            return $"~/Views/Themes/{product.ViewAlias}.cshtml";
        }
    }
}
