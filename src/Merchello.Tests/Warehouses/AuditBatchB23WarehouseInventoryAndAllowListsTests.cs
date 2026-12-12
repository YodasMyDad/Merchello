using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Suppliers.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Warehouses;

[Collection("Integration Tests")]
public class AuditBatchB23WarehouseInventoryAndAllowListsTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB23WarehouseInventoryAndAllowListsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task S08_01_WarehouseService_EnforcesStoreCatalogAllowList_OnSharedWarehouseReadsAndWrites()
    {
        _fixture.ResetDatabase();

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var warehouseService = _fixture.GetService<IWarehouseService>();
        var productService = _fixture.GetService<IProductService>();

        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var storeB = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b"
        })).ResultObject!;

        // Store B restricts catalog to assigned products and warehouses to assigned warehouses
        await _fixture.DbContext.MerchelloStores
            .Where(s => s.Id == storeB.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.RestrictCatalogToAssignedProducts, true)
                .SetProperty(x => x.RestrictWarehousesToAssigned, true));

        var builder = _fixture.CreateDataBuilder();
        var sharedW1 = builder.CreateWarehouse("Shared W1", "GB");
        var sharedW2 = builder.CreateWarehouse("Shared W2", "GB");
        var privateWA = builder.CreateWarehouse("Store A Private WH", "GB");
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Simple", "simple");

        var rootA = builder.CreateProductRoot("Store A Exclusive", taxGroup, productType);
        var productA = builder.CreateProduct("SKU-A", rootA, 10m);
        productA.Sku = "SKU-A";
        builder.AddWarehouseToProductRoot(rootA, sharedW1);
        builder.AddWarehouseToProductRoot(rootA, privateWA);
        builder.CreateProductWarehouse(productA, sharedW1, stock: 25, trackStock: true, reorderPoint: 30);
        builder.CreateProductWarehouse(productA, privateWA, stock: 15, trackStock: true);

        var rootB = builder.CreateProductRoot("Store B Product", taxGroup, productType);
        var productB = builder.CreateProduct("SKU-B", rootB, 20m);
        productB.Sku = "SKU-B";
        builder.AddWarehouseToProductRoot(rootB, sharedW1);
        builder.CreateProductWarehouse(productB, sharedW1, stock: 5, trackStock: true, reorderPoint: 10);
        await builder.SaveChangesAsync();

        _fixture.DbContext.MerchelloStoreProducts.Add(new MerchelloStoreProduct { StoreId = storeB.Id, ProductRootId = rootB.Id });
        _fixture.DbContext.MerchelloStoreWarehouses.AddRange(
            new MerchelloStoreWarehouse { StoreId = storeB.Id, WarehouseId = sharedW1.Id },
            new MerchelloStoreWarehouse { StoreId = storeB.Id, WarehouseId = sharedW2.Id });
        _fixture.DbContext.InventoryMovements.AddRange(
            new InventoryMovementFactory().Create(productA.Id, sharedW1.Id, InventoryMovementType.ManualSet, 0, 25, 0, 0, "Seed A", actorName: "Admin"),
            new InventoryMovementFactory().Create(productB.Id, sharedW1.Id, InventoryMovementType.ManualSet, 0, 5, 0, 0, "Seed B", actorName: "Admin"));
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey))
        {
            // Reads exclude Store A's exclusive product even inside shared warehouse W1
            (await warehouseService.GetProductStockLevels(productA.Id)).ShouldBeEmpty();
            (await warehouseService.GetProductStockLevels(productB.Id)).Count.ShouldBe(1);

            var inv = await warehouseService.GetWarehouseInventory(sharedW1.Id);
            inv.Select(x => x.ProductId).ShouldBe([productB.Id]);

            var low = await warehouseService.GetLowStockProducts(sharedW1.Id);
            low.Select(x => x.ProductId).ShouldBe([productB.Id]);

            var paged = await warehouseService.GetWarehouseInventoryPagedAsync(new WarehouseInventoryQueryParameters { WarehouseId = sharedW1.Id });
            paged.Items.Select(x => x.ProductId).ShouldBe([productB.Id]);

            var movements = await warehouseService.GetInventoryMovementsAsync(new InventoryMovementQueryParameters { WarehouseId = sharedW1.Id });
            movements.Items.Select(x => x.ProductId).ShouldBe([productB.Id]);

            // Writes reject Store A's exclusive product
            (await warehouseService.SetProductStock(new SetProductStockParameters { ProductId = productA.Id, WarehouseId = sharedW1.Id, Stock = 0 })).Success.ShouldBeFalse();
            (await warehouseService.AdjustStock(new StockAdjustmentParameters { ProductId = productA.Id, WarehouseId = sharedW1.Id, Adjustment = -5 })).Success.ShouldBeFalse();
            (await warehouseService.TransferStock(new TransferStockParameters { ProductId = productA.Id, FromWarehouseId = sharedW1.Id, ToWarehouseId = sharedW2.Id, Quantity = 5 })).Success.ShouldBeFalse();
            (await warehouseService.AddWarehouseToProductRoot(new AddWarehouseToProductRootParameters { ProductRootId = rootA.Id, WarehouseId = sharedW2.Id, PriorityOrder = 1 })).Success.ShouldBeFalse();
            (await warehouseService.RemoveWarehouseFromProductRoot(rootA.Id, sharedW1.Id)).Success.ShouldBeFalse();
            (await warehouseService.UpdateWarehousePriority(new UpdateWarehousePriorityParameters { ProductRootId = rootA.Id, WarehouseId = sharedW1.Id, NewPriorityOrder = 9 })).Success.ShouldBeFalse();
            (await warehouseService.AddProductsToWarehouseAsync(sharedW2.Id, [rootA.Id])).Success.ShouldBeFalse();
            (await warehouseService.RemoveProductsFromWarehouseAsync(sharedW1.Id, [rootA.Id])).Success.ShouldBeFalse();

            // WarehousesApiController.GetWarehouseProducts returns 404 + empty page for Store A's private warehouse
            var controller = new WarehousesApiController(
                warehouseService,
                Mock.Of<ISupplierService>(),
                Mock.Of<ILocationsService>(),
                Mock.Of<IShippingService>(),
                productService,
                Mock.Of<IFtpClientFactory>(),
                new AddressFactory())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };

            var page = await controller.GetWarehouseProducts(privateWA.Id);
            controller.Response.StatusCode.ShouldBe(StatusCodes.Status404NotFound);
            page.Items.ShouldBeEmpty();
        }

        // Verify Store A's stock at sharedW1 was untouched
        _fixture.DbContext.ChangeTracker.Clear();
        var pwA = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == productA.Id && pw.WarehouseId == sharedW1.Id);
        pwA.Stock.ShouldBe(25);
    }

    [Fact]
    public async Task S08_01_FulfilmentSyncService_SyncProductsAsync_ScopesToStoreCatalogAndAllowedWarehouses()
    {
        _fixture.ResetDatabase();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var notificationPublisher = _fixture.GetService<IMerchelloNotificationPublisher>();

        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var storeB = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b"
        })).ResultObject!;

        await _fixture.DbContext.MerchelloStores
            .Where(s => s.Id == storeB.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.RestrictCatalogToAssignedProducts, true)
                .SetProperty(x => x.RestrictWarehousesToAssigned, true));

        var builder = _fixture.CreateDataBuilder();
        var globalConfig = builder.CreateFulfilmentProviderConfiguration(providerKey: "shipbob", displayName: "Global SB", isEnabled: true);
        globalConfig.StoreId = null;
        var storeBConfig = builder.CreateFulfilmentProviderConfiguration(providerKey: "shipbob", displayName: "Store B SB", isEnabled: true);
        storeBConfig.StoreId = storeB.Id;

        var whB = builder.CreateWarehouse("WH B", "GB");
        whB.FulfilmentProviderConfigurationId = globalConfig.Id;
        var whAOnly = builder.CreateWarehouse("WH A Only", "GB");
        whAOnly.FulfilmentProviderConfigurationId = globalConfig.Id;

        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Simple", "simple");

        var rootA = builder.CreateProductRoot("Store A Exclusive", taxGroup, productType);
        var prodA = builder.CreateProduct("PROD-A", rootA, 10m);
        prodA.Sku = "SYNC-A-EXCL";
        prodA.CanPurchase = true;
        builder.AddWarehouseToProductRoot(rootA, whB);
        builder.CreateProductWarehouse(prodA, whB, stock: 10);

        var rootBAllowed = builder.CreateProductRoot("Store B Allowed", taxGroup, productType);
        var prodBAllowed = builder.CreateProduct("PROD-B-OK", rootBAllowed, 15m);
        prodBAllowed.Sku = "SYNC-B-OK";
        prodBAllowed.CanPurchase = true;
        builder.AddWarehouseToProductRoot(rootBAllowed, whB);
        builder.CreateProductWarehouse(prodBAllowed, whB, stock: 10);

        var rootBWrongWh = builder.CreateProductRoot("Store B Unallowed WH", taxGroup, productType);
        var prodBWrongWh = builder.CreateProduct("PROD-B-WH", rootBWrongWh, 15m);
        prodBWrongWh.Sku = "SYNC-B-WRONG-WH";
        prodBWrongWh.CanPurchase = true;
        builder.AddWarehouseToProductRoot(rootBWrongWh, whAOnly);
        builder.CreateProductWarehouse(prodBWrongWh, whAOnly, stock: 10);

        await builder.SaveChangesAsync();

        _fixture.DbContext.MerchelloStoreProducts.AddRange(
            new MerchelloStoreProduct { StoreId = storeB.Id, ProductRootId = rootBAllowed.Id },
            new MerchelloStoreProduct { StoreId = storeB.Id, ProductRootId = rootBWrongWh.Id });
        _fixture.DbContext.MerchelloStoreWarehouses.Add(new MerchelloStoreWarehouse { StoreId = storeB.Id, WarehouseId = whB.Id });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        List<string> syncedSkus = [];
        var providerMock = new Mock<IFulfilmentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new FulfilmentProviderMetadata
        {
            Key = "shipbob",
            DisplayName = "ShipBob",
            SupportsProductSync = true
        });
        providerMock
            .Setup(p => p.SyncProductsAsync(It.IsAny<IEnumerable<FulfilmentProduct>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<FulfilmentProduct>, CancellationToken>((items, _) => syncedSkus.AddRange(items.Select(i => i.Sku)))
            .ReturnsAsync(new FulfilmentSyncResult { Success = true, ItemsProcessed = 1, ItemsSucceeded = 1 });

        var managerMock = new Mock<IFulfilmentProviderManager>();
        managerMock
            .Setup(m => m.GetConfiguredProviderAsync(storeBConfig.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(providerMock.Object, storeBConfig));

        var syncService = new FulfilmentSyncService(
            scopeProvider,
            managerMock.Object,
            notificationPublisher,
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentSyncService>.Instance,
            new InventoryMovementFactory(),
            storeContext);

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey))
        {
            var log = await syncService.SyncProductsAsync(storeBConfig.Id);
            log.Status.ShouldBe(FulfilmentSyncStatus.Completed);
        }

        syncedSkus.ShouldBe(["SYNC-B-OK"]);
    }

    [Fact]
    public async Task S08_08_DeleteWarehouseAndProductRemoval_BlockActiveOrdersAndReservedStock_AndLogAuditMovements()
    {
        _fixture.ResetDatabase();

        var warehouseService = _fixture.GetService<IWarehouseService>();
        var inventoryService = _fixture.GetService<IInventoryService>();

        var builder = _fixture.CreateDataBuilder();
        var whWithOrder = builder.CreateWarehouse("Order WH", "GB");
        var whWithReserved = builder.CreateWarehouse("Reserved WH", "GB");
        var whClean = builder.CreateWarehouse("Audit WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", whWithOrder);
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Simple", "simple");

        var root1 = builder.CreateProductRoot("Root 1", taxGroup, productType);
        var prod1 = builder.CreateProduct("Prod 1", root1, 10m);
        builder.AddWarehouseToProductRoot(root1, whWithReserved);
        builder.AddWarehouseToProductRoot(root1, whClean);
        builder.CreateProductWarehouse(prod1, whWithReserved, stock: 10, trackStock: true);
        builder.CreateProductWarehouse(prod1, whClean, stock: 12, trackStock: true);

        var root2 = builder.CreateProductRoot("Root 2", taxGroup, productType);
        var prod2 = builder.CreateProduct("Prod 2", root2, 10m);
        builder.AddWarehouseToProductRoot(root2, whClean);
        builder.CreateProductWarehouse(prod2, whClean, stock: 8, trackStock: true);

        // Active unshipped order referencing whWithOrder (0 shipments!)
        var invoice = builder.CreateInvoice(total: 10m);
        var order = builder.CreateOrder(invoice, whWithOrder, shippingOption, OrderStatus.ReadyToFulfill);
        builder.CreateLineItem(order, prod1, quantity: 1, amount: 10m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Reserve 3 units at whWithReserved
        (await inventoryService.ReserveStockAsync(prod1.Id, whWithReserved.Id, 3)).ResultObject.ShouldBeTrue();

        // 1. DeleteWarehouse fails (even with force: true) when active orders reference the warehouse
        var delOrderWh = await warehouseService.DeleteWarehouse(whWithOrder.Id, force: true);
        delOrderWh.Success.ShouldBeFalse();
        delOrderWh.Messages.ShouldContain(m => m.Message!.Contains("active order", StringComparison.OrdinalIgnoreCase));

        // 2. DeleteWarehouse, RemoveWarehouseFromProductRoot, and RemoveProductsFromWarehouseAsync all fail when ReservedStock > 0
        var delReservedWh = await warehouseService.DeleteWarehouse(whWithReserved.Id, force: true);
        delReservedWh.Success.ShouldBeFalse();
        delReservedWh.Messages.ShouldContain(m => m.Message!.Contains("reserved stock", StringComparison.OrdinalIgnoreCase));

        var remRoot = await warehouseService.RemoveWarehouseFromProductRoot(root1.Id, whWithReserved.Id);
        remRoot.Success.ShouldBeFalse();

        var remBulk = await warehouseService.RemoveProductsFromWarehouseAsync(whWithReserved.Id, [root1.Id]);
        remBulk.Success.ShouldBeFalse();

        // ProductWarehouse row with reserved stock remains intact
        _fixture.DbContext.ChangeTracker.Clear();
        var intactPw = await _fixture.DbContext.ProductWarehouses.FirstOrDefaultAsync(pw => pw.ProductId == prod1.Id && pw.WarehouseId == whWithReserved.Id);
        intactPw.ShouldNotBeNull();
        intactPw!.ReservedStock.ShouldBe(3);

        // 3. Removing unreserved stock via RemoveWarehouseFromProductRoot & RemoveProductsFromWarehouseAsync writes InventoryMovement audit rows (StockAfter = 0)
        (await warehouseService.RemoveWarehouseFromProductRoot(root1.Id, whClean.Id)).Success.ShouldBeTrue();
        (await warehouseService.RemoveProductsFromWarehouseAsync(whClean.Id, [root2.Id])).Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var auditMovements = await _fixture.DbContext.InventoryMovements
            .Where(m => m.WarehouseId == whClean.Id && m.StockAfter == 0)
            .ToListAsync();
        auditMovements.ShouldContain(m => m.ProductId == prod1.Id && m.StockBefore == 12 && m.StockAfter == 0);
        auditMovements.ShouldContain(m => m.ProductId == prod2.Id && m.StockBefore == 8 && m.StockAfter == 0);
    }

    [Fact]
    public async Task S08_14_InventoryService_ReserveStockWithReferenceAsync_RecordsReferenceLineItemId_ForStandardProduct()
    {
        _fixture.ResetDatabase();

        var inventoryService = _fixture.GetService<IInventoryService>();
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Ref WH", "GB");
        var product = builder.CreateProduct("Standard Product");
        builder.CreateProductWarehouse(product, warehouse, stock: 10, trackStock: true);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var lineItemId = Guid.NewGuid();
        var reserveResult = await inventoryService.ReserveStockWithReferenceAsync(product.Id, warehouse.Id, 2, lineItemId);
        reserveResult.Success.ShouldBeTrue();
        reserveResult.ResultObject.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var movement = await _fixture.DbContext.InventoryMovements
            .FirstOrDefaultAsync(m => m.ProductId == product.Id && m.WarehouseId == warehouse.Id && m.MovementType == InventoryMovementType.Reserved);
        movement.ShouldNotBeNull();
        movement!.ReferenceId.ShouldBe(lineItemId);
        movement.ReferenceType.ShouldBe("LineItem");
    }
}
