using System.Text;
using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals.Handlers;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.ProductSync;
using Merchello.Core.ProductSync.Dtos;
using Merchello.Core.ProductSync.Factories;
using Merchello.Core.ProductSync.Models;
using Merchello.Core.ProductSync.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Tests.DataSync;
using Merchello.Tests.Mcp.Review;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.IO;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Products;

/// <summary>
/// Every way to change the cost of a component also changes the bundles that contain it, and the bundles around those.
/// </summary>
[Collection("Integration Tests")]
public class BundleCostRouteTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly BundleTestCatalog _catalog;

    public BundleCostRouteTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _catalog = new BundleTestCatalog(fixture);
    }

    [Fact]
    public async Task ProductEditor()
    {
        var (mug, inner, outer) = await CreateAsync();
        var controller = ActivatorUtilities.CreateInstance<ProductsApiController>(
            _fixture.GetService<IServiceProvider>(),
            Mock.Of<IGoogleShoppingCategoryService>(),
            Mock.Of<IContentTypeService>(),
            Mock.Of<IDataTypeService>());

        var response = await controller.UpdateVariant(mug.ProductRootId, mug.Id, new UpdateVariantDto { CostOfGoods = 6m }, CancellationToken.None);

        response.ShouldBeOfType<OkObjectResult>();
        await ShouldHaveNewCostsAsync(mug, inner, outer);
    }

    [Fact]
    public async Task BatchEditor_WhichSavesOneVariantAfterTheOther()
    {
        var (mug, inner, outer) = await CreateAsync();
        var spoon = await _catalog.CreateProductAsync("Spoon", 1m);
        await _catalog.SaveBundleAsync(inner, (mug, 2), (spoon, 4));

        await _catalog.SaveCostAsync(mug, 6m);
        await _catalog.SaveCostAsync(spoon, 2m);

        (await _catalog.GetCostsAsync(inner, outer)).ShouldBe([20m, 60m]);
    }

    [Theory]
    [InlineData(DataSyncUpdateMode.CreateAndUpdate)]
    [InlineData(DataSyncUpdateMode.PatchNonEmpty)]
    public async Task ProductImport(DataSyncUpdateMode mode)
    {
        var (mug, inner, outer) = await CreateAsync();
        var runner = new DataSyncTestRunner(_fixture);
        // The file still holds the old costs of the bundles. The rows of the bundles must not write them back.
        var csv = CsvTestEditor.Edit(await runner.ExportAsync(DataSyncEntityType.Products), "Variant SKU", mug.Sku!, "Cost per item", "6");

        await runner.ImportAsync(DataSyncEntityType.Products, csv, o => o.UpdateMode = mode);

        await ShouldHaveNewCostsAsync(mug, inner, outer);
    }

    [Fact]
    public async Task ProductSyncImport()
    {
        var (mug, inner, outer) = await CreateAsync();
        var contentRoot = Directory.CreateTempSubdirectory("bundle-costs-");
        try
        {
            var service = CreateProductSyncService(contentRoot.FullName);
            var export = await service.StartExportAsync(new StartProductExportDto { Profile = ProductSyncProfile.ShopifyStrict }, "user", "User");
            (await service.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
            var artifact = await service.OpenExportArtifactAsync(export.ResultObject!.Id);
            using var reader = new StreamReader(artifact!.Value.Stream, Encoding.UTF8);
            var csv = CsvTestEditor.Edit(await reader.ReadToEndAsync(), "Variant SKU", mug.Sku!, "Cost per item", "6");

            var import = await service.StartImportAsync(
                new MemoryStream(Encoding.UTF8.GetBytes(csv)), "products.csv", new StartProductImportDto { Profile = ProductSyncProfile.ShopifyStrict }, "user", "User");
            import.Success.ShouldBeTrue(string.Join("; ", import.Messages.Select(m => m.Message)));
            (await service.TryProcessNextQueuedRunAsync()).ShouldBeTrue();
            var issues = await service.GetIssuesAsync(import.ResultObject!.Id, ProductSyncIssueSeverity.Error, 1, 50);
            issues.Items.Select(i => i.Message).ShouldBeEmpty();
        }
        finally
        {
            contentRoot.Delete(recursive: true);
        }

        await ShouldHaveNewCostsAsync(mug, inner, outer);
    }

    [Fact]
    public async Task McpProposal()
    {
        var (mug, inner, outer) = await CreateAsync();
        var engine = new McpProposalTestEngine(_fixture, [new UpdateProductProposalHandler(_fixture.GetService<IProductService>())]);
        var staged = await engine.Service.StageAsync(McpActionKind.UpdateProduct, engine.StageContext, JsonSerializer.SerializeToElement(new
        {
            productRootId = mug.ProductRootId,
            variantUpdates = new[] { new { variantId = mug.Id, costOfGoods = 6m } }
        }));
        staged.Success.ShouldBeTrue(string.Join("; ", staged.Messages.Select(m => m.Message)));

        var result = await engine.Service.ExecuteAsync(
            staged.ResultObject!.Id, staged.ResultObject.ConfirmationPhrase, engine.User, McpProposalTestEngine.BaseUrl);

        result.Succeeded.ShouldBeTrue(result.ErrorMessage);
        await ShouldHaveNewCostsAsync(mug, inner, outer);
    }

    private async Task<(Product Mug, Product Inner, Product Outer)> CreateAsync()
    {
        var mug = await _catalog.CreateProductAsync("Mug", 4m);
        var inner = await _catalog.CreateProductAsync("Inner");
        var outer = await _catalog.CreateProductAsync("Outer");
        await _catalog.SaveBundleAsync(inner, (mug, 2));
        await _catalog.SaveBundleAsync(outer, (inner, 3));
        (await _catalog.GetCostsAsync(mug, inner, outer)).ShouldBe([4m, 8m, 24m]);
        return (mug, inner, outer);
    }

    private async Task ShouldHaveNewCostsAsync(Product mug, Product inner, Product outer) =>
        (await _catalog.GetCostsAsync(mug, inner, outer)).ShouldBe([6m, 12m, 36m]);

    private ProductSyncService CreateProductSyncService(string contentRoot)
    {
        var settings = Options.Create(new ProductSyncSettings { ArtifactStoragePath = "ProductSync", MaxCsvBytes = 1024 * 1024 });
        return new ProductSyncService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new ShopifyCsvMapper(),
            new ShopifyCsvImportValidator(),
            new ProductSyncArtifactService(
                Mock.Of<IHostEnvironment>(h => h.ContentRootPath == contentRoot),
                settings,
                NullLogger<ProductSyncArtifactService>.Instance),
            new ProductSyncRunFactory(),
            new ProductSyncIssueFactory(),
            _fixture.GetService<IProductService>(),
            _fixture.GetService<IProductTypeService>(),
            _fixture.GetService<ITaxService>(),
            Mock.Of<IMediaService>(),
            null!,
            new MediaUrlGeneratorCollection(() => []),
            Mock.Of<IShortStringHelper>(),
            Mock.Of<IContentTypeBaseServiceProvider>(),
            Mock.Of<IHttpClientFactory>(),
            Options.Create(new MerchelloSettings { Store = new StoreSettings { WebsiteUrl = "https://shop.example.com" } }),
            settings,
            NullLogger<ProductSyncService>.Instance,
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            _fixture.GetService<IStoreContext>(),
            _fixture.GetService<IMerchelloMultiStoreService>());
    }
}
