using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.ProductSync;
using Merchello.Core.ProductSync.Dtos;
using Merchello.Core.ProductSync.Factories;
using Merchello.Core.ProductSync.Models;
using Merchello.Core.ProductSync.Services;
using Merchello.Core.ProductSync.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.ProductSync.Services;

/// <summary>
/// Wave 3 regression tests for MEM-05: ProductSyncService multi-batch keyset-paged CSV streaming export.
/// </summary>
[Collection("Integration Tests")]
public class Wave3ProductSyncStreamingTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public Wave3ProductSyncStreamingTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task ProductSyncExport_MultiBatchKeysetStreaming_ProducesCompleteCsvAcrossAllBatches()
    {
        // Arrange - Seed 5 product roots (each with 1 variant) and force ExportBatchSize = 2 (3 batches: 2 + 2 + 1)
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Sync Warehouse");
        var taxGroup = dataBuilder.CreateTaxGroup("Standard VAT", 20m);

        var expectedSkus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i <= 5; i++)
        {
            var root = dataBuilder.CreateProductRoot($"Sync Root {i}", taxGroup);
            root.RootUrl = $"sync-root-{i}";
            var variant = dataBuilder.CreateProduct($"Sync Variant {i}", root, price: 20m + i);
            variant.Sku = $"SYNC-SKU-{i}";
            expectedSkus.Add(variant.Sku);
            dataBuilder.AddWarehouseToProductRoot(root, warehouse);
            dataBuilder.CreateProductWarehouse(variant, warehouse, stock: 10);
        }

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var contentRoot = Path.Combine(Path.GetTempPath(), $"merchello-wave3-sync-{Guid.NewGuid():N}");
        Directory.CreateDirectory(contentRoot);
        var hostEnvMock = new Mock<IHostEnvironment>();
        hostEnvMock.SetupGet(x => x.ContentRootPath).Returns(contentRoot);

        var productSyncSettings = new ProductSyncSettings();
        var artifactService = new ProductSyncArtifactService(
            hostEnvMock.Object,
            Options.Create(productSyncSettings),
            NullLogger<ProductSyncArtifactService>.Instance);
        var csvMapper = new ShopifyCsvMapper();

        var concreteService = new ProductSyncService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            csvMapper,
            new ShopifyCsvImportValidator(),
            artifactService,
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
            Options.Create(new MerchelloSettings
            {
                Store = new StoreSettings { WebsiteUrl = "https://test.example.com" }
            }),
            Options.Create(productSyncSettings),
            NullLogger<ProductSyncService>.Instance);
        concreteService.ExportBatchSize = 2;

        try
        {
            // Act
            var startResult = await concreteService.StartExportAsync(
                new StartProductExportDto { Profile = ProductSyncProfile.ShopifyStrict },
                requestedByUserId: "test-user",
                requestedByUserName: "Test User");
            startResult.Success.ShouldBeTrue();
            var runId = startResult.ResultObject!.Id;

            var processed = await concreteService.TryProcessNextQueuedRunAsync();
            processed.ShouldBeTrue();

            var run = await concreteService.GetRunAsync(runId);
            run.ShouldNotBeNull();
            run!.Status.ShouldBe(ProductSyncRunStatus.Completed);
            run.ItemsProcessed.ShouldBe(5);
            run.ItemsSucceeded.ShouldBe(5);
            run.ItemsFailed.ShouldBe(0);

            var download = await concreteService.OpenExportArtifactAsync(runId);
            download.ShouldNotBeNull();

            await using (download!.Value.Stream)
            {
                var parsed = await csvMapper.ParseAsync(download.Value.Stream, ProductSyncProfile.ShopifyStrict);

                // Assert - Header matches BaseExportHeaders and all 5 products exported cleanly across 3 batches
                parsed.Headers.ShouldBe(ShopifyCsvSchema.BaseExportHeaders);
                parsed.Rows.Count.ShouldBe(5);
                parsed.Rows
                    .Select(r => r[ShopifyCsvSchema.VariantSku]!)
                    .ShouldBe(expectedSkus, ignoreOrder: true);
            }
        }
        finally
        {
            if (Directory.Exists(contentRoot))
            {
                Directory.Delete(contentRoot, recursive: true);
            }
        }
    }
}
