using System.Text;
using System.Text.Json;
using Merchello.Core.Customers.Models;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Returns.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// MG-2: the DataSync import revert must never destroy data it cannot prove it owns, and must
/// report honestly when part of an import could not be rolled back.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditDataSyncRevertSafetyTests
{
    private const string InventoryHeader =
        "Handle,SKU,Location,Available (not editable),On hand (current),Committed (not editable),HS Code\n";

    private const string CustomersHeader =
        "Customer ID,First Name,Last Name,Email,Phone,Accepts Email Marketing,Tax Exempt,Tags,Note\n";

    private const string OrdersHeader =
        "Name,Email,Created at,Financial Status,Paid at,Fulfillment Status,Fulfilled at,Currency,Subtotal,Shipping,Taxes,Total,Discount Code,Discount Amount,Refunded Amount,Outstanding Balance,Payment Method,Shipping Method,Lineitem quantity,Lineitem name,Lineitem price,Lineitem sku,Lineitem taxable,Billing Name,Billing Address1,Billing City,Billing Country,Billing Zip\n";

    private readonly ServiceTestFixture _fixture;

    public PostAuditDataSyncRevertSafetyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task MG2b_RevertingAnEarlierInventoryRun_LeavesTheLaterRunsStock_AndReportsTheSkip()
    {
        var (variant, warehouse) = await SeedVariantWithStockAsync("WID-A", stock: 5, reorderPoint: 3);
        var dataSyncService = _fixture.GetService<IDataSyncService>();

        // Run A: 5 -> 100
        var runA = await ImportAsync(dataSyncService, "inventory-a.csv", InventoryHeader + "widget,WID-A,Main Warehouse,100,100,0,\n");
        runA.ItemsUpdated.ShouldBe(1);

        // 30 units sell, then run B sets 250
        await SetStockAsync(variant.Id, warehouse.Id, stock: 70);
        var runB = await ImportAsync(dataSyncService, "inventory-b.csv", InventoryHeader + "widget,WID-A,Main Warehouse,250,250,0,\n");
        runB.ItemsUpdated.ShouldBe(1);
        (await GetStockRowAsync(variant.Id, warehouse.Id)).Stock.ShouldBe(250);

        // Reverting A out of order must not write A's before-image (5) over B's 250
        var revertA = await dataSyncService.RevertRunAsync(runA.Id);
        revertA.Success.ShouldBeTrue(Describe(revertA));

        (await GetStockRowAsync(variant.Id, warehouse.Id)).Stock.ShouldBe(250);
        revertA.ResultObject!.Summary!.RevertedRecordCount.ShouldBe(0);
        revertA.ResultObject.StageMessage.ShouldNotBeNull();
        revertA.ResultObject.StageMessage.ShouldContain("could not be reverted");
        revertA.Messages.ShouldContain(m => m.ResultMessageType == ResultMessageType.Warning);

        // Reverting B (the latest run, value untouched since) still restores B's before-image
        var revertB = await dataSyncService.RevertRunAsync(runB.Id);
        revertB.Success.ShouldBeTrue(Describe(revertB));
        (await GetStockRowAsync(variant.Id, warehouse.Id)).Stock.ShouldBe(70);
        revertB.ResultObject!.Summary!.RevertedRecordCount.ShouldBe(1);
        revertB.Messages.ShouldNotContain(m => m.ResultMessageType == ResultMessageType.Warning);
    }

    [Fact]
    public async Task Reverting_an_import_keeps_the_stock_another_store_imported_later_and_tells_nothing_about_that_store()
    {
        var (variant, warehouse) = await SeedVariantWithStockAsync("WID-S", stock: 5, reorderPoint: null);
        var (storeA, storeB) = (NewStore("store-a", 1), NewStore("store-b", 2));
        await using (var db = _fixture.CreateDbContext())
        {
            db.MerchelloStores.AddRange(storeA, storeB);
            await db.SaveChangesAsync();
        }

        var storeContext = _fixture.GetService<IStoreContext>();
        var dataSyncService = _fixture.GetService<IDataSyncService>();
        DataSyncRunDto runA, runB;
        using (storeContext.BeginScope(storeA.Id, storeA.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            runA = await ImportAsync(dataSyncService, "stock-a.csv", InventoryHeader + "widget,WID-S,Main Warehouse,100,100,0,\n");
        }

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            runB = await ImportAsync(dataSyncService, "stock-b.csv", InventoryHeader + "widget,WID-S,Main Warehouse,250,250,0,\n");
        }

        (runA.StoreId, runB.StoreId).ShouldBe((storeA.Id, storeB.Id));

        using (storeContext.BeginScope(storeA.Id, storeA.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var revert = await dataSyncService.RevertRunAsync(runA.Id);

            revert.Success.ShouldBeTrue(Describe(revert));
            revert.ResultObject!.Summary!.RevertedRecordCount.ShouldBe(0);
            var answer = JsonSerializer.Serialize(new { revert.ResultObject, revert.Messages });
            answer.ShouldContain("1 stock level(s) imported again by a later run");
            foreach (var secret in new[] { storeB.Id.ToString(), storeB.StoreKey, storeB.StoreName, runB.Id.ToString(), "stock-b.csv" })
            {
                answer.ShouldNotContain(secret, Case.Insensitive);
            }
        }

        (await GetStockRowAsync(variant.Id, warehouse.Id)).Stock.ShouldBe(250);
    }

    [Fact]
    public async Task MG2b_LegacyStockRecordWithoutImportedValue_IsNotRevertedWhenALaterRunTouchedTheRow()
    {
        var (variant, warehouse) = await SeedVariantWithStockAsync("WID-L", stock: 250, reorderPoint: null);
        var rootId = variant.ProductRootId;
        var recordFactory = new DataSyncRunRecordFactory();

        var runA = NewCompletedRun(DataSyncEntityType.Inventory);
        var runB = NewCompletedRun(DataSyncEntityType.Inventory);
        runB.StartedAtUtc = DateTime.UtcNow;
        runB.CompletedAtUtc = DateTime.UtcNow;

        // Legacy 7-part keys (no imported value): A took 5 -> 100, B later took 100 -> 250
        var recordA = recordFactory.Create(runA.Id, "InventoryStock", variant.Id, DataSyncRecordAction.Updated,
            $"stock:{rootId:N}:{warehouse.Id:N}:5:1::");
        recordA.DateCreatedUtc = DateTime.UtcNow.AddHours(-2);
        var recordB = recordFactory.Create(runB.Id, "InventoryStock", variant.Id, DataSyncRecordAction.Updated,
            $"stock:{rootId:N}:{warehouse.Id:N}:100:1::");
        recordB.DateCreatedUtc = DateTime.UtcNow.AddHours(-1);

        await using (var db = _fixture.CreateDbContext())
        {
            db.DataSyncRuns.AddRange(runA, runB);
            db.DataSyncRunRecords.AddRange(recordA, recordB);
            await db.SaveChangesAsync();
        }

        var revertA = await _fixture.GetService<IDataSyncService>().RevertRunAsync(runA.Id);
        revertA.Success.ShouldBeTrue(Describe(revertA));

        (await GetStockRowAsync(variant.Id, warehouse.Id)).Stock.ShouldBe(250);
        revertA.ResultObject!.Summary!.RevertedRecordCount.ShouldBe(0);
        revertA.ResultObject.StageMessage.ShouldNotBeNull();
        revertA.ResultObject.StageMessage.ShouldContain("could not be reverted");
    }

    [Fact]
    public async Task MG2b_StockSoldSinceTheImport_IsNotOverwritten_AndLaterReorderPointEditsSurviveARevert()
    {
        var (sold, warehouse) = await SeedVariantWithStockAsync("WID-SOLD", stock: 5, reorderPoint: 3);
        var (pristine, _) = await SeedVariantWithStockAsync("WID-KEEP", stock: 8, reorderPoint: 3, warehouse: warehouse);
        var dataSyncService = _fixture.GetService<IDataSyncService>();

        var run = await ImportAsync(
            dataSyncService,
            "inventory.csv",
            InventoryHeader +
            "widget,WID-SOLD,Main Warehouse,100,100,0,\n" +
            "widget,WID-KEEP,Main Warehouse,40,40,0,\n");
        run.ItemsUpdated.ShouldBe(2);

        // 30 units of WID-SOLD sell; a merchant raises the reorder point of the untouched WID-KEEP row
        await SetStockAsync(sold.Id, warehouse.Id, stock: 70);
        await SetStockAsync(pristine.Id, warehouse.Id, stock: 40, reorderPoint: 11);

        var revert = await dataSyncService.RevertRunAsync(run.Id);
        revert.Success.ShouldBeTrue(Describe(revert));

        // The sold-down row keeps its live level (writing 5 back would erase 30 sales)
        (await GetStockRowAsync(sold.Id, warehouse.Id)).Stock.ShouldBe(70);

        // The untouched row is restored, but the later manual reorder-point edit is preserved
        var keepRow = await GetStockRowAsync(pristine.Id, warehouse.Id);
        keepRow.Stock.ShouldBe(8);
        keepRow.ReorderPoint.ShouldBe(11);

        revert.ResultObject!.Summary!.RevertedRecordCount.ShouldBe(1);
        revert.ResultObject.StageMessage.ShouldNotBeNull();
        revert.ResultObject.StageMessage.ShouldContain("could not be reverted");
    }

    [Fact]
    public async Task MG2a_CustomerUpdateImport_IsNotReportedAsACleanRevert()
    {
        var builder = _fixture.CreateDataBuilder();
        var existing = builder.CreateCustomer("update.target@example.com", "Uma", "Target");
        existing.TaxExempt = false;
        existing.AcceptsMarketing = false;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var run = await ImportAsync(
            dataSyncService,
            "customers.csv",
            CustomersHeader + "501,Uma,Target,update.target@example.com,,yes,true,,\n");
        run.ItemsUpdated.ShouldBe(1);

        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Customers.AsNoTracking().SingleAsync(c => c.Id == existing.Id)).TaxExempt.ShouldBeTrue();
        }

        var revert = await dataSyncService.RevertRunAsync(run.Id);
        revert.Success.ShouldBeTrue(Describe(revert));

        // The update has no stored before-image, so it cannot be restored: the outcome must say so
        revert.ResultObject!.StageMessage.ShouldNotBeNull();
        revert.ResultObject.StageMessage.ShouldContain("could not be reverted");
        revert.ResultObject.StageMessage.ShouldContain("updated customer");
        revert.ResultObject.Summary!.RevertedRecordCount.ShouldBe(0);
        revert.Messages.ShouldContain(m => m.ResultMessageType == ResultMessageType.Warning);

        var persisted = await dataSyncService.GetRunAsync(run.Id);
        persisted!.StageMessage.ShouldBe(revert.ResultObject.StageMessage);
    }

    [Fact]
    public async Task MG2c_ImportedInvoiceWithAPostImportPayment_SurvivesTheRevert_WhileAPristineInvoiceIsRemoved()
    {
        var builder = _fixture.CreateDataBuilder();
        builder.CreateWarehouse("Main Warehouse");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var run = await ImportAsync(
            dataSyncService,
            "orders.csv",
            OrdersHeader +
            "PA-2001,pristine.buyer@example.com,2024-06-10T10:00:00Z,paid,2024-06-10T10:00:05Z,fulfilled,2024-06-11T14:00:00Z,USD,50.00,10.00,0.00,60.00,,0.00,0.00,0.00,Shopify Payments,Standard,1,Blue Widget,50.00,BW-1,true,Pat Pristine,1 High St,London,GB,SW1A 1AA\n" +
            "PA-2002,open.buyer@example.com,2024-06-12T10:00:00Z,pending,,unfulfilled,,USD,60.00,5.00,0.00,65.00,,0.00,0.00,65.00,Bank Transfer,Express,1,Red Widget,60.00,RW-1,true,Olive Open,2 High St,London,GB,SW1A 1AA\n");
        run.ItemsCreated.ShouldBe(2);

        Guid pristineInvoiceId;
        Guid openInvoiceId;
        Guid capturedPaymentId;
        await using (var db = _fixture.CreateDbContext())
        {
            pristineInvoiceId = (await db.Invoices.AsNoTracking().SingleAsync(i => i.InvoiceNumber == "PA-2001")).Id;
            var openInvoice = await db.Invoices.SingleAsync(i => i.InvoiceNumber == "PA-2002");
            openInvoiceId = openInvoice.Id;

            // A real payment is captured on the imported open order AFTER the import
            var captured = _fixture.GetService<PaymentFactory>().CreateManualPayment(
                invoiceId: openInvoice.Id,
                amount: 65.00m,
                currencyCode: "USD",
                storeCurrencyCode: "USD",
                pricingExchangeRate: null,
                paymentMethod: "Bank Transfer",
                description: "Captured after import");
            capturedPaymentId = captured.Id;
            db.Payments.Add(captured);
            await db.SaveChangesAsync();
        }

        var revert = await dataSyncService.RevertRunAsync(run.Id);
        revert.Success.ShouldBeTrue(Describe(revert));

        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Invoices.AsNoTracking().AnyAsync(i => i.Id == pristineInvoiceId)).ShouldBeFalse();
            (await db.Invoices.AsNoTracking().AnyAsync(i => i.Id == openInvoiceId)).ShouldBeTrue();
            (await db.Payments.AsNoTracking().AnyAsync(p => p.Id == capturedPaymentId)).ShouldBeTrue();

            // The buyer of the surviving invoice keeps their customer record; the pristine buyer is removed
            (await db.Customers.AsNoTracking().AnyAsync(c => c.Email == "open.buyer@example.com")).ShouldBeTrue();
            (await db.Customers.AsNoTracking().AnyAsync(c => c.Email == "pristine.buyer@example.com")).ShouldBeFalse();
        }

        revert.ResultObject!.StageMessage.ShouldNotBeNull();
        revert.ResultObject.StageMessage.ShouldContain("could not be reverted");
        revert.ResultObject.StageMessage.ShouldContain("invoice");
    }

    [Fact]
    public async Task MG2c_ImportedInvoiceReferencedByAReturn_IsSkippedInsteadOfFailingTheWholeRevert()
    {
        var builder = _fixture.CreateDataBuilder();
        builder.CreateWarehouse("Main Warehouse");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var run = await ImportAsync(
            dataSyncService,
            "orders.csv",
            OrdersHeader +
            "PA-3001,plain.buyer@example.com,2024-06-10T10:00:00Z,paid,2024-06-10T10:00:05Z,fulfilled,2024-06-11T14:00:00Z,USD,50.00,10.00,0.00,60.00,,0.00,0.00,0.00,Shopify Payments,Standard,1,Blue Widget,50.00,BW-1,true,Pat Plain,1 High St,London,GB,SW1A 1AA\n" +
            "PA-3002,return.buyer@example.com,2024-06-12T10:00:00Z,paid,2024-06-12T10:00:05Z,fulfilled,2024-06-13T14:00:00Z,USD,60.00,5.00,0.00,65.00,,0.00,0.00,0.00,Shopify Payments,Express,1,Red Widget,60.00,RW-1,true,Rita Return,2 High St,London,GB,SW1A 1AA\n");
        run.ItemsCreated.ShouldBe(2);

        Guid plainInvoiceId;
        Guid returnedInvoiceId;
        await using (var db = _fixture.CreateDbContext())
        {
            plainInvoiceId = (await db.Invoices.AsNoTracking().SingleAsync(i => i.InvoiceNumber == "PA-3001")).Id;
            var returned = await db.Invoices.AsNoTracking().SingleAsync(i => i.InvoiceNumber == "PA-3002");
            returnedInvoiceId = returned.Id;

            db.Returns.Add(new Return
            {
                InvoiceId = returned.Id,
                CustomerId = returned.CustomerId,
                RmaNumber = "RMA-PA-3002",
                CurrencyCode = "USD",
                RefundAmount = 65.00m
            });
            await db.SaveChangesAsync();
        }

        var revert = await dataSyncService.RevertRunAsync(run.Id);
        revert.Success.ShouldBeTrue(Describe(revert));

        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Invoices.AsNoTracking().AnyAsync(i => i.Id == plainInvoiceId)).ShouldBeFalse();
            (await db.Invoices.AsNoTracking().AnyAsync(i => i.Id == returnedInvoiceId)).ShouldBeTrue();
            (await db.Returns.AsNoTracking().AnyAsync(r => r.InvoiceId == returnedInvoiceId)).ShouldBeTrue();
        }

        revert.ResultObject!.Status.ShouldBe(DataSyncRunStatus.Reverted);
        revert.ResultObject.StageMessage.ShouldNotBeNull();
        revert.ResultObject.StageMessage.ShouldContain("could not be reverted");
    }

    [Fact]
    public async Task MG2d_CreatedCustomers_AreDeletedThroughTheCustomerService_AndCustomersWithHistoryAreKept()
    {
        var builder = _fixture.CreateDataBuilder();
        var segment = builder.CreateCustomerSegment("Imported VIPs");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var dataSyncService = _fixture.GetService<IDataSyncService>();
        var run = await ImportAsync(
            dataSyncService,
            "customers.csv",
            CustomersHeader +
            "601,Cleo,Clean,cleo.clean@example.com,,no,false,,\n" +
            "602,Hank,History,hank.history@example.com,,no,false,,\n");
        run.ItemsCreated.ShouldBe(2);

        Guid cleanCustomerId;
        Guid historyCustomerId;
        await using (var db = _fixture.CreateDbContext())
        {
            cleanCustomerId = (await db.Customers.AsNoTracking().SingleAsync(c => c.Email == "cleo.clean@example.com")).Id;
            historyCustomerId = (await db.Customers.AsNoTracking().SingleAsync(c => c.Email == "hank.history@example.com")).Id;

            // Unenforced references that only ICustomerService.DeleteAsync cleans up
            db.CustomerSegmentMembers.Add(new CustomerSegmentMember { SegmentId = segment.Id, CustomerId = cleanCustomerId });
            await db.SaveChangesAsync();
        }

        // Hank placed an order after the import: financial history must block the hard delete
        var historyBuilder = _fixture.CreateDataBuilder();
        var hank = await _fixture.DbContext.Customers.SingleAsync(c => c.Id == historyCustomerId);
        historyBuilder.CreateInvoice(hank.Email, 40m, hank);
        await historyBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var revert = await dataSyncService.RevertRunAsync(run.Id);
        revert.Success.ShouldBeTrue(Describe(revert));

        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Customers.AsNoTracking().AnyAsync(c => c.Id == cleanCustomerId)).ShouldBeFalse();
            (await db.CustomerSegmentMembers.AsNoTracking().AnyAsync(m => m.CustomerId == cleanCustomerId))
                .ShouldBeFalse("the reverted customer's segment membership must not be orphaned");

            (await db.Customers.AsNoTracking().AnyAsync(c => c.Id == historyCustomerId)).ShouldBeTrue();
        }

        revert.ResultObject!.Summary!.RevertedRecordCount.ShouldBe(1);
        revert.ResultObject.StageMessage.ShouldNotBeNull();
        revert.ResultObject.StageMessage.ShouldContain("could not be reverted");
    }

    [Fact]
    public async Task MG2e_StaleIncompleteRevertClaim_CanBeTakenOver_WhileAFreshClaimStillBlocks()
    {
        // A crash mid-revert leaves RevertedAtUtc set with the status still un-reverted
        var crashed = NewCompletedRun(DataSyncEntityType.Customers);
        crashed.RevertedAtUtc = DateTime.UtcNow.AddMinutes(-45);
        crashed.StageMessage = "Reverting...";

        var inFlight = NewCompletedRun(DataSyncEntityType.Customers);
        inFlight.RevertedAtUtc = DateTime.UtcNow.AddMinutes(-2);
        inFlight.StageMessage = "Reverting...";

        await using (var db = _fixture.CreateDbContext())
        {
            db.DataSyncRuns.AddRange(crashed, inFlight);
            await db.SaveChangesAsync();
        }

        var dataSyncService = _fixture.GetService<IDataSyncService>();

        var blocked = await dataSyncService.RevertRunAsync(inFlight.Id);
        blocked.Success.ShouldBeFalse();
        (await dataSyncService.GetRunAsync(inFlight.Id))!.Status.ShouldBe(DataSyncRunStatus.Completed);

        var takenOver = await dataSyncService.RevertRunAsync(crashed.Id);
        takenOver.Success.ShouldBeTrue(Describe(takenOver));
        takenOver.ResultObject!.Status.ShouldBe(DataSyncRunStatus.Reverted);

        // A completed revert is final: it can never be claimed again
        var again = await dataSyncService.RevertRunAsync(crashed.Id);
        again.Success.ShouldBeFalse();
    }

    private static MerchelloStore NewStore(string key, int sortOrder) => new()
    {
        Id = Guid.NewGuid(),
        StoreKey = key,
        StoreName = $"Shop {key}",
        IsActive = true,
        SortOrder = sortOrder
    };

    private static DataSyncRun NewCompletedRun(DataSyncEntityType entityType) => new()
    {
        Id = Guid.NewGuid(),
        Direction = DataSyncDirection.Import,
        EntityType = entityType,
        SourceAdapterAlias = "generic-csv",
        InputFileName = "seeded.csv",
        Status = DataSyncRunStatus.Completed,
        CurrentStage = DataSyncStage.Verification,
        StartedAtUtc = DateTime.UtcNow.AddHours(-3),
        CompletedAtUtc = DateTime.UtcNow.AddHours(-3),
        DateCreatedUtc = DateTime.UtcNow.AddHours(-3)
    };

    private static string Describe<T>(CrudResult<T> result) =>
        string.Join("; ", result.Messages.Select(m => m.Message));

    private async Task<(Product Variant, Warehouse Warehouse)> SeedVariantWithStockAsync(
        string sku,
        int stock,
        int? reorderPoint,
        Warehouse? warehouse = null)
    {
        var builder = _fixture.CreateDataBuilder();
        warehouse = warehouse == null
            ? builder.CreateWarehouse("Main Warehouse")
            : await _fixture.DbContext.Warehouses.SingleAsync(w => w.Id == warehouse.Id);

        var taxGroup = builder.CreateTaxGroup($"Standard {sku}", 20m);
        var productType = builder.CreateProductType($"Goods {sku}", $"goods-{sku.ToLowerInvariant()}");
        var root = builder.CreateProductRoot($"Widget {sku}", taxGroup, productType);
        var variant = builder.CreateProduct($"Widget {sku}", root, 10m);
        variant.Sku = sku;
        builder.AddWarehouseToProductRoot(root, warehouse);
        variant.ProductWarehouses.Add(new ProductWarehouse
        {
            ProductId = variant.Id,
            WarehouseId = warehouse.Id,
            Stock = stock,
            TrackStock = true,
            ReorderPoint = reorderPoint
        });
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (variant, warehouse);
    }

    private async Task SetStockAsync(Guid productId, Guid warehouseId, int stock, int? reorderPoint = null)
    {
        await using var db = _fixture.CreateDbContext();
        var row = await db.ProductWarehouses.SingleAsync(pw => pw.ProductId == productId && pw.WarehouseId == warehouseId);
        row.Stock = stock;
        if (reorderPoint.HasValue)
        {
            row.ReorderPoint = reorderPoint;
        }

        await db.SaveChangesAsync();
    }

    private async Task<ProductWarehouse> GetStockRowAsync(Guid productId, Guid warehouseId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.ProductWarehouses.AsNoTracking()
            .SingleAsync(pw => pw.ProductId == productId && pw.WarehouseId == warehouseId);
    }

    private static async Task<DataSyncRunDto> ImportAsync(IDataSyncService service, string fileName, string csv)
    {
        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var session = await service.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            Content = ms,
            FileName = fileName
        });
        session.Success.ShouldBeTrue(Describe(session));

        var commit = await service.CommitSessionAsync(session.ResultObject!.Id, "test-user", "Test Admin");
        commit.Success.ShouldBeTrue(Describe(commit));

        (await service.TryProcessNextQueuedRunAsync()).ShouldBeTrue();

        var run = await service.GetRunAsync(commit.ResultObject!.Id);
        run.ShouldNotBeNull();
        run.Status.ShouldBeOneOf(DataSyncRunStatus.Completed, DataSyncRunStatus.CompletedWithErrors);
        return run;
    }
}
