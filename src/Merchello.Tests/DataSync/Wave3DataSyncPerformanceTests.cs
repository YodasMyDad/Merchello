using System.Text;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.DataSync.Services.Processors;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Wave 3 regression tests for MEM-06 (O(1) Shopify:Handle lookup on import)
/// and MEM-05 (multi-batch keyset-paged CSV streaming across all 4 DataSync processors).
/// </summary>
[Collection("Integration Tests")]
public class Wave3DataSyncPerformanceTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public Wave3DataSyncPerformanceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task ProductDataSyncProcessor_ImportAndReimportWithCustomRootUrls_MatchesByPreloadedShopifyHandle()
    {
        // Arrange
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main Warehouse");
        var taxGroup = dataBuilder.CreateTaxGroup("Standard VAT", 20m);
        await dataBuilder.SaveChangesAsync();

        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var productService = _fixture.GetService<IProductService>();

        var csv = new StringBuilder();
        csv.AppendLine("Handle,Title,Body (HTML),Vendor,Type,Published,Status,Variant SKU,Variant Price,Variant Taxable,Variant Inventory Tracker,Variant Inventory Qty");
        for (var i = 1; i <= 5; i++)
        {
            csv.AppendLine($"handle-{i},Product {i},<p>Desc {i}</p>,BrandX,Gear,true,active,SKU-{i},{10 + i}.00,true,shopify,10");
        }

        // First import creates 5 roots with Shopify:Handle stored in ExtendedData
        var run1 = await RunProductImportAsync(dataSyncService, csv.ToString(), taxGroup.Id, warehouse.Id);
        run1.Status.ShouldBe(DataSyncRunStatus.Completed);
        run1.ItemsCreated.ShouldBe(5);

        // Mutate every RootUrl so URL lookup misses and lookup MUST succeed via preloaded Shopify:Handle dictionary
        _fixture.DbContext.ChangeTracker.Clear();
        var roots = await _fixture.DbContext.RootProducts.ToListAsync();
        roots.Count.ShouldBe(5);
        foreach (var root in roots)
        {
            root.RootUrl = $"custom-renamed-slug/{root.Id:N}";
        }
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Act - Re-import the exact same 5 handles with updated titles
        var updatedCsv = csv.ToString().Replace("Product ", "Updated Product ");
        var run2 = await RunProductImportAsync(dataSyncService, updatedCsv, taxGroup.Id, warehouse.Id);

        // Assert - All 5 resolved via Shopify:Handle and updated in place (zero duplicates created)
        run2.Status.ShouldBe(DataSyncRunStatus.Completed);
        run2.ItemsCreated.ShouldBe(0);
        run2.ItemsUpdated.ShouldBe(5);

        _fixture.DbContext.ChangeTracker.Clear();
        var allRoots = await _fixture.DbContext.RootProducts.AsNoTracking().ToListAsync();
        allRoots.Count.ShouldBe(5);
        allRoots.All(r => r.RootName!.StartsWith("Updated Product ", StringComparison.Ordinal)).ShouldBeTrue();
        (await productService.GetProductRoot(allRoots[0].Id)).ShouldNotBeNull();
    }

    [Fact]
    public async Task AllDataSyncProcessors_MultiBatchStreamingExport_MatchesHeadersAndRowCountsAcrossBatches()
    {
        // Arrange - Seed 5 records of each entity type (products, inventory, customers, orders)
        _fixture.ResetDatabase();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Export Warehouse");
        var taxGroup = dataBuilder.CreateTaxGroup("Standard VAT", 20m);
        var reviewFactory = _fixture.GetService<Core.Reviews.Factories.ReviewFactory>();

        for (var i = 1; i <= 5; i++)
        {
            var root = dataBuilder.CreateProductRoot($"Export Product {i}", taxGroup);
            var product = dataBuilder.CreateProduct($"Variant {i}", root, price: 15m + i);
            product.Sku = $"EXP-SKU-{i}";
            dataBuilder.AddWarehouseToProductRoot(root, warehouse);
            dataBuilder.CreateProductWarehouse(product, warehouse, stock: 20 + i, trackStock: true);

            var customer = dataBuilder.CreateCustomer($"export-cust-{i}@example.com", $"First{i}", $"Last{i}");
            var invoice = dataBuilder.CreateInvoice(customer.Email, total: 50m + i, customer: customer);
            invoice.InvoiceNumber = $"EXP-INV-{i:D3}";
            var order = dataBuilder.CreateOrder(invoice, warehouse);
            dataBuilder.CreateLineItem(order, product, quantity: 1);

            var review = reviewFactory.CreateReview(
                productRootId: root.Id,
                authorName: $"Reviewer {i}",
                rating: 5,
                body: $"Great product #{i}",
                status: Core.Reviews.Models.ReviewStatus.Approved,
                authorEmail: customer.Email,
                customerId: customer.Id,
                invoiceId: invoice.Id,
                isVerifiedBuyer: true);
            _fixture.DbContext.ProductReviews.Add(review);
        }

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var csvEngine = _fixture.GetService<IDataSyncCsvEngine>();
        var processors = _fixture.GetService<IEnumerable<IDataSyncEntityProcessor>>().ToList();

        // Force ExportBatchSize = 2 so 5 records span 3 keyset-paged DB batches (2 + 2 + 1)
        foreach (var processor in processors)
        {
            switch (processor)
            {
                case ProductDataSyncProcessor p: p.ExportBatchSize = 2; break;
                case OrderDataSyncProcessor o: o.ExportBatchSize = 2; break;
                case CustomerDataSyncProcessor c: c.ExportBatchSize = 2; break;
                case InventoryDataSyncProcessor inv: inv.ExportBatchSize = 2; break;
                case ReviewDataSyncProcessor rev: rev.ExportBatchSize = 2; break;
            }

            var req = new StartDataSyncExportDto
            {
                EntityType = processor.EntityType,
                SourceAdapterAlias = "shopify-csv"
            };

            // Act - Stream export into memory and compare against ExportAsync
            await using var stream = new MemoryStream();
            var (streamItemCount, streamRowCount) = await processor.ExportStreamAsync(req, stream, csvEngine);
            var (bufferedItemCount, bufferedHeaders, bufferedRows) = await processor.ExportAsync(req);

            stream.Position = 0;
            var parsed = await csvEngine.ParseAndInspectAsync(stream);

            // Assert - Identical item counts, row counts, and headers across multiple keyset batches
            streamItemCount.ShouldBe(5, $"Processor {processor.EntityType} should export all 5 items across 3 keyset batches");
            streamItemCount.ShouldBe(bufferedItemCount);
            streamRowCount.ShouldBe(bufferedRows.Count);
            parsed.Rows.Count.ShouldBe(streamRowCount);
            parsed.Headers.ShouldBe(bufferedHeaders);
        }
    }

    private static async Task<DataSyncRunDto> RunProductImportAsync(
        IDataSyncService dataSyncService,
        string csv,
        Guid taxGroupId,
        Guid warehouseId)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var sessionRes = await dataSyncService.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            FileName = "products.csv",
            Content = stream,
            EntityType = DataSyncEntityType.Products
        });
        sessionRes.Success.ShouldBeTrue();
        var session = sessionRes.ResultObject!;

        session.Options.DefaultTaxGroupId = taxGroupId;
        session.Options.DefaultWarehouseId = warehouseId;
        session.Options.AllowUrlChangeOnUpdate = false;

        var updateRes = await dataSyncService.UpdateSessionAsync(session.Id, new UpdateDataSyncSessionDto
        {
            Options = session.Options
        });
        updateRes.Success.ShouldBeTrue();

        var commitRes = await dataSyncService.CommitSessionAsync(session.Id, "test-admin", "Test Admin");
        commitRes.Success.ShouldBeTrue();
        var runId = commitRes.ResultObject!.Id;

        await dataSyncService.TryProcessNextQueuedRunAsync();
        var finalRun = await dataSyncService.GetRunAsync(runId);
        finalRun.ShouldNotBeNull();
        return finalRun!;
    }
}
