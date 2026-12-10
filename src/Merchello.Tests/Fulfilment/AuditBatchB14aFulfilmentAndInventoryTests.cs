using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Tests.Fulfilment.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Fulfilment;

[Collection("Integration Tests")]
public class AuditBatchB14aFulfilmentAndInventoryTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB14aFulfilmentAndInventoryTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task S08_01_ExplodedBundleItemizedWebhook_MapsComponentsAllocatesStockAndShipsOrder_SingleAndSplitParcel()
    {
        _fixture.ResetDatabase();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var inventoryService = _fixture.GetService<IInventoryService>();
        var statusHandler = _fixture.GetService<IOrderStatusHandler>();
        var notificationPublisher = _fixture.GetService<IMerchelloNotificationPublisher>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("3PL WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse);
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Bundle", "bundle");

        var compARoot = builder.CreateProductRoot("Comp A Root", taxGroup, productType);
        var compA = builder.CreateProduct("Comp A", compARoot, 10m);
        compA.Sku = "COMP-A";
        builder.AddWarehouseToProductRoot(compARoot, warehouse);
        builder.CreateProductWarehouse(compA, warehouse, stock: 10, trackStock: true, reservedStock: 0);

        var compBRoot = builder.CreateProductRoot("Comp B Root", taxGroup, productType);
        var compB = builder.CreateProduct("Comp B", compBRoot, 15m);
        compB.Sku = "COMP-B";
        builder.AddWarehouseToProductRoot(compBRoot, warehouse);
        builder.CreateProductWarehouse(compB, warehouse, stock: 10, trackStock: true, reservedStock: 0);

        var bundleRoot = builder.CreateProductRoot("Starter Bundle Root", taxGroup, productType);
        var bundle = builder.CreateProduct("Starter Bundle", bundleRoot, 30m);
        bundle.Sku = "BUNDLE-1";
        bundle.IsBundle = true;
        bundle.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
        builder.AddWarehouseToProductRoot(bundleRoot, warehouse);
        builder.CreateProductWarehouse(bundle, warehouse, stock: 0, trackStock: false, reservedStock: 0);
        await builder.SaveChangesAsync();

        _fixture.DbContext.ProductBundleComponents.AddRange(
            new ProductBundleComponent { BundleProductId = bundle.Id, ComponentProductId = compA.Id, Quantity = 2, SortOrder = 0 },
            new ProductBundleComponent { BundleProductId = bundle.Id, ComponentProductId = compB.Id, Quantity = 1, SortOrder = 1 });
        await _fixture.DbContext.SaveChangesAsync();

        // Reserve 2 bundles total (1 for single-parcel order, 1 for split-parcel order)
        (await inventoryService.ReserveStockAsync(bundle.Id, warehouse.Id, 2)).ResultObject.ShouldBeTrue();

        // Order 1: single itemized shipment webhook with both component SKUs
        var invoice1 = builder.CreateInvoice(total: 30m);
        var order1 = builder.CreateOrder(invoice1, warehouse, shippingOption, OrderStatus.Processing);
        order1.FulfilmentProviderReference = "3PL-ORD-1";
        builder.CreateLineItem(order1, bundle, quantity: 1, amount: 30m);

        // Order 2: split-parcel webhooks (Parcel 1 = COMP-A x2, Parcel 2 = COMP-B x1)
        var invoice2 = builder.CreateInvoice(total: 30m);
        var order2 = builder.CreateOrder(invoice2, warehouse, shippingOption, OrderStatus.Processing);
        order2.FulfilmentProviderReference = "3PL-ORD-2";
        builder.CreateLineItem(order2, bundle, quantity: 1, amount: 30m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = new FulfilmentService(
            scopeProvider,
            new Mock<IFulfilmentProviderManager>().Object,
            new ShipmentFactory(),
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentService>.Instance,
            inventoryService,
            notificationPublisher,
            statusHandler);

        // 1. Single itemized shipment for Order 1
        var ship1Result = await service.ProcessShipmentUpdateAsync(new FulfilmentShipmentUpdate
        {
            ProviderReference = "3PL-ORD-1",
            ProviderShipmentId = "SHIP-1",
            TrackingNumber = "TRK-1",
            Carrier = "UPS",
            ShippedDate = DateTime.UtcNow,
            Items =
            [
                new FulfilmentShippedItem { Sku = "COMP-A", QuantityShipped = 2 },
                new FulfilmentShippedItem { Sku = "COMP-B", QuantityShipped = 1 }
            ]
        });

        ship1Result.Success.ShouldBeTrue();
        ship1Result.ResultObject.ShouldNotBeNull();
        ship1Result.ResultObject.LineItems.Count.ShouldBe(1);
        ship1Result.ResultObject.LineItems[0].Sku.ShouldBe("BUNDLE-1");
        ship1Result.ResultObject.LineItems[0].Quantity.ShouldBe(1);

        _fixture.DbContext.ChangeTracker.Clear();
        var persistedOrder1 = await _fixture.DbContext.Orders.FindAsync(order1.Id);
        persistedOrder1!.Status.ShouldBe(OrderStatus.Shipped);

        var pwAAfter1 = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == compA.Id && pw.WarehouseId == warehouse.Id);
        var pwBAfter1 = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == compB.Id && pw.WarehouseId == warehouse.Id);
        pwAAfter1.Stock.ShouldBe(8);
        pwAAfter1.ReservedStock.ShouldBe(2); // 2 remaining for Order 2
        pwBAfter1.Stock.ShouldBe(9);
        pwBAfter1.ReservedStock.ShouldBe(1); // 1 remaining for Order 2

        // 2. Split-parcel Shipment 2a (only COMP-A x2)
        var ship2aResult = await service.ProcessShipmentUpdateAsync(new FulfilmentShipmentUpdate
        {
            ProviderReference = "3PL-ORD-2",
            ProviderShipmentId = "SHIP-2A",
            TrackingNumber = "TRK-2A",
            Carrier = "UPS",
            ShippedDate = DateTime.UtcNow,
            Items = [new FulfilmentShippedItem { Sku = "COMP-A", QuantityShipped = 2 }]
        });
        ship2aResult.Success.ShouldBeTrue();
        ship2aResult.ResultObject!.LineItems.Count.ShouldBe(0); // Bundle not yet complete

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Orders.FindAsync(order2.Id))!.Status.ShouldBe(OrderStatus.Processing);
        var pwAAfter2a = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == compA.Id && pw.WarehouseId == warehouse.Id);
        pwAAfter2a.Stock.ShouldBe(6);
        pwAAfter2a.ReservedStock.ShouldBe(0);

        // 3. Split-parcel Shipment 2b (COMP-B x1 completes bundle -> no double-allocation of COMP-A!)
        var ship2bResult = await service.ProcessShipmentUpdateAsync(new FulfilmentShipmentUpdate
        {
            ProviderReference = "3PL-ORD-2",
            ProviderShipmentId = "SHIP-2B",
            TrackingNumber = "TRK-2B",
            Carrier = "UPS",
            ShippedDate = DateTime.UtcNow,
            Items = [new FulfilmentShippedItem { Sku = "COMP-B", QuantityShipped = 1 }]
        });
        ship2bResult.Success.ShouldBeTrue();
        ship2bResult.ResultObject!.LineItems.Count.ShouldBe(1);
        ship2bResult.ResultObject.LineItems[0].Sku.ShouldBe("BUNDLE-1");
        ship2bResult.ResultObject.LineItems[0].Quantity.ShouldBe(1);

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Orders.FindAsync(order2.Id))!.Status.ShouldBe(OrderStatus.Shipped);
        var pwAAfter2b = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == compA.Id && pw.WarehouseId == warehouse.Id);
        var pwBAfter2b = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == compB.Id && pw.WarehouseId == warehouse.Id);
        pwAAfter2b.Stock.ShouldBe(6); // Not double-allocated!
        pwAAfter2b.ReservedStock.ShouldBe(0);
        pwBAfter2b.Stock.ShouldBe(8);
        pwBAfter2b.ReservedStock.ShouldBe(0);
    }

    [Fact]
    public async Task XB_01_FulfilmentServiceSubmitAndCancel_BindsOrderStoreScopeUnderAllStoresScope()
    {
        _fixture.ResetDatabase();

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();

        var storeB = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b"
        })).ResultObject!;

        var builder = _fixture.CreateDataBuilder();
        var configB = builder.CreateFulfilmentProviderConfiguration(providerKey: "test-provider", displayName: "Store B 3PL", isEnabled: true);
        configB.StoreId = storeB.Id;
        var warehouse = builder.CreateWarehouse("Store B WH", "GB");
        warehouse.FulfilmentProviderConfigurationId = configB.Id;
        var shippingOption = builder.CreateShippingOption("Standard", warehouse);
        var invoice = builder.CreateInvoice(total: 50m);
        invoice.StoreId = storeB.Id;
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        order.StoreId = storeB.Id;
        var product = builder.CreateProduct("Widget");
        builder.CreateLineItem(order, product, quantity: 1, amount: 50m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var testProvider = new TestFulfilmentProvider();
        var observedStoreIds = new List<Guid?>();
        var providerManagerMock = new Mock<IFulfilmentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetConfiguredProviderAsync(configB.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                observedStoreIds.Add(storeContext.CurrentStoreId);
                // Mirror FulfilmentProviderManager: Store B's override is ONLY visible when StoreContext is bound to Store B
                return storeContext.CurrentStoreId == storeB.Id
                    ? new RegisteredFulfilmentProvider(testProvider, configB)
                    : null;
            });

        var service = new FulfilmentService(
            scopeProvider,
            providerManagerMock.Object,
            new ShipmentFactory(),
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentService>.Instance,
            storeContext: storeContext,
            multiStoreService: multiStoreService);

        // Execute under All Stores scope (default backoffice admin view)
        using (storeContext.BeginAllStoresScope())
        {
            var submitResult = await service.SubmitOrderAsync(order.Id);
            submitResult.Success.ShouldBeTrue();
            submitResult.ResultObject!.FulfilmentProviderReference.ShouldNotBeNullOrEmpty();

            var cancelResult = await service.CancelOrderAsync(order.Id);
            cancelResult.Success.ShouldBeTrue();
        }

        observedStoreIds.Count.ShouldBe(2);
        observedStoreIds.ShouldAllBe(id => id == storeB.Id);
    }

    [Fact]
    public async Task S08_02_FulfilmentSyncLogsAndShipmentService_EnforceStoreScopeIsolation()
    {
        _fixture.ResetDatabase();

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var shipmentService = _fixture.GetService<IShipmentService>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await multiStoreService.GetDefaultStoreAsync())!;

        var storeB = (await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "Store B",
            StoreKey = "store-b"
        })).ResultObject!;

        var builder = _fixture.CreateDataBuilder();
        var configA = builder.CreateFulfilmentProviderConfiguration(providerKey: "provider-a", displayName: "Store A 3PL");
        configA.StoreId = null; // Default / global store
        var configB = builder.CreateFulfilmentProviderConfiguration(providerKey: "provider-b", displayName: "Store B 3PL");
        configB.StoreId = storeB.Id;

        var warehouse = builder.CreateWarehouse("WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse);
        var product = builder.CreateProduct("Item");
        builder.CreateProductWarehouse(product, warehouse, stock: 20, trackStock: true);
        var invoiceA = builder.CreateInvoice(total: 25m);
        invoiceA.StoreId = defaultStore.Id;
        var orderA = builder.CreateOrder(invoiceA, warehouse, shippingOption, OrderStatus.Processing);
        orderA.StoreId = defaultStore.Id;
        var lineItemA = builder.CreateLineItem(orderA, product, quantity: 1, amount: 25m);
        await builder.SaveChangesAsync();

        var logA = new FulfilmentSyncLog
        {
            ProviderConfigurationId = configA.Id,
            SyncType = FulfilmentSyncType.InventoryIn,
            Status = FulfilmentSyncStatus.Completed,
            StartedAt = DateTime.UtcNow
        };
        var logB = new FulfilmentSyncLog
        {
            ProviderConfigurationId = configB.Id,
            SyncType = FulfilmentSyncType.InventoryIn,
            Status = FulfilmentSyncStatus.Completed,
            StartedAt = DateTime.UtcNow
        };
        _fixture.DbContext.FulfilmentSyncLogs.AddRange(logA, logB);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Create shipment on Store A order while in Store A scope
        Shipment shipmentA;
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            var created = await shipmentService.CreateShipmentAsync(new CreateShipmentParameters
            {
                OrderId = orderA.Id,
                LineItems = new Dictionary<Guid, int> { [lineItemA.Id] = 1 },
                Carrier = "UPS",
                TrackingNumber = "TRK-A"
            });
            created.Success.ShouldBeTrue();
            shipmentA = created.ResultObject!;
        }

        var syncService = new FulfilmentSyncService(
            scopeProvider,
            new Mock<IFulfilmentProviderManager>().Object,
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentSyncService>.Instance,
            new InventoryMovementFactory(),
            storeContext);

        // Under Default Store (Store A): Store B's sync log MUST NOT be visible even when explicitly filtering by configB.Id
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            var historyA = await syncService.GetSyncHistoryAsync(new FulfilmentSyncLogQueryParameters());
            historyA.Items.Select(l => l.Id).ShouldContain(logA.Id);
            historyA.Items.Select(l => l.Id).ShouldNotContain(logB.Id);

            var filteredForB = await syncService.GetSyncHistoryAsync(new FulfilmentSyncLogQueryParameters
            {
                ProviderConfigurationId = configB.Id
            });
            filteredForB.Items.ShouldBeEmpty();
            (await syncService.GetSyncLogByIdAsync(logB.Id)).ShouldBeNull();
        }

        // Under Store B: Store A's shipment MUST NOT be mutable via ShipmentService.UpdateShipmentStatusAsync
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
        {
            var crossStoreStatus = await shipmentService.UpdateShipmentStatusAsync(new UpdateShipmentStatusParameters
            {
                ShipmentId = shipmentA.Id,
                NewStatus = ShipmentStatus.Shipped
            });
            crossStoreStatus.Success.ShouldBeFalse();
            crossStoreStatus.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("Shipment not found"));
        }
    }

    [Fact]
    public async Task S08_03_CreateShipmentRejectsInsufficientTrackedStock_AndSyncInventoryHandlesConcurrentReservations()
    {
        _fixture.ResetDatabase();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var inventoryService = _fixture.GetService<IInventoryService>();
        var shipmentService = _fixture.GetService<IShipmentService>();

        var builder = _fixture.CreateDataBuilder();
        var config = builder.CreateFulfilmentProviderConfiguration(providerKey: "sync-3pl", displayName: "Sync 3PL", isEnabled: true);
        config.InventorySyncMode = InventorySyncMode.Full;
        var warehouse = builder.CreateWarehouse("Sync WH", "GB");
        warehouse.FulfilmentProviderConfigurationId = config.Id;
        var shippingOption = builder.CreateShippingOption("Standard", warehouse);

        var lowStockProduct = builder.CreateProduct("Low Stock Item");
        lowStockProduct.Sku = "SKU-LOW";
        builder.CreateProductWarehouse(lowStockProduct, warehouse, stock: 1, trackStock: true, reservedStock: 1);

        var syncProduct1 = builder.CreateProduct("Sync Item 1");
        syncProduct1.Sku = "SKU-SYNC-1";
        builder.CreateProductWarehouse(syncProduct1, warehouse, stock: 50, trackStock: true, reservedStock: 0);

        var syncProduct2 = builder.CreateProduct("Sync Item 2");
        syncProduct2.Sku = "SKU-SYNC-2";
        builder.CreateProductWarehouse(syncProduct2, warehouse, stock: 50, trackStock: true, reservedStock: 0);

        var invoice = builder.CreateInvoice(total: 100m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Processing);
        var lineItem = builder.CreateLineItem(order, lowStockProduct, quantity: 3, amount: 30m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // 1. CreateShipmentAsync MUST reject before committing Shipment when tracked stock < requested qty
        var shipmentResult = await shipmentService.CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = order.Id,
            LineItems = new Dictionary<Guid, int> { [lineItem.Id] = 3 },
            Carrier = "UPS",
            TrackingNumber = "TRK-FAIL"
        });
        shipmentResult.Success.ShouldBeFalse();
        shipmentResult.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("Insufficient stock"));

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Shipments.CountAsync(s => s.OrderId == order.Id)).ShouldBe(0);

        // 2. Concurrent ReserveStockAsync + FulfilmentSyncService.SyncInventoryAsync MUST NOT throw DbUpdateConcurrencyException or lose ReservedStock
        var providerMock = new Mock<IFulfilmentProvider>();
        providerMock.SetupGet(p => p.Metadata).Returns(new FulfilmentProviderMetadata
        {
            Key = "sync-3pl",
            DisplayName = "Sync 3PL",
            SupportsInventorySync = true
        });
        providerMock
            .Setup(p => p.GetInventoryLevelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new FulfilmentInventoryLevel { Sku = "SKU-SYNC-1", AvailableQuantity = 40 },
                new FulfilmentInventoryLevel { Sku = "SKU-SYNC-2", AvailableQuantity = 25 }
            ]);

        var providerManagerMock = new Mock<IFulfilmentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetConfiguredProviderAsync(config.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(providerMock.Object, config));

        var syncService = new FulfilmentSyncService(
            scopeProvider,
            providerManagerMock.Object,
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentSyncService>.Instance,
            new InventoryMovementFactory());

        var reserveTasks = Enumerable.Range(0, 5)
            .Select(_ => Task.Run(() => inventoryService.ReserveStockAsync(syncProduct1.Id, warehouse.Id, 2)))
            .ToArray();
        var syncTask = Task.Run(() => syncService.SyncInventoryAsync(config.Id));

        await Task.WhenAll(reserveTasks);
        var syncLog = await syncTask;

        syncLog.Status.ShouldBe(FulfilmentSyncStatus.Completed);
        syncLog.ItemsFailed.ShouldBe(0);
        syncLog.ItemsSucceeded.ShouldBe(2);
        reserveTasks.ShouldAllBe(t => t.Result.ResultObject);

        _fixture.DbContext.ChangeTracker.Clear();
        var pw1 = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == syncProduct1.Id && pw.WarehouseId == warehouse.Id);
        var pw2 = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == syncProduct2.Id && pw.WarehouseId == warehouse.Id);
        pw1.ReservedStock.ShouldBe(10); // None of the 5x2 reservations lost!
        pw1.Stock.ShouldBeGreaterThanOrEqualTo(pw1.ReservedStock);
        pw2.Stock.ShouldBe(25);
    }

    [Fact]
    public async Task S08_06_ProcessStatusUpdate_RejectsBackwardTransition_AndReleasesReservationsOnCancel()
    {
        _fixture.ResetDatabase();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var inventoryService = _fixture.GetService<IInventoryService>();
        var statusHandler = _fixture.GetService<IOrderStatusHandler>();
        var notificationPublisher = _fixture.GetService<IMerchelloNotificationPublisher>();

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse);
        var product = builder.CreateProduct("Reserved Widget");
        builder.CreateProductWarehouse(product, warehouse, stock: 20, trackStock: true, reservedStock: 0);

        var invoice1 = builder.CreateInvoice(total: 50m);
        var shippedOrder = builder.CreateOrder(invoice1, warehouse, shippingOption, OrderStatus.Shipped);
        shippedOrder.FulfilmentProviderReference = "3PL-SHIPPED";

        var invoice2 = builder.CreateInvoice(total: 50m);
        var processingOrder = builder.CreateOrder(invoice2, warehouse, shippingOption, OrderStatus.Processing);
        processingOrder.FulfilmentProviderReference = "3PL-CANCEL-ME";
        builder.CreateLineItem(processingOrder, product, quantity: 4, amount: 12.5m);
        await builder.SaveChangesAsync();

        (await inventoryService.ReserveStockAsync(product.Id, warehouse.Id, 4)).ResultObject.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = new FulfilmentService(
            scopeProvider,
            new Mock<IFulfilmentProviderManager>().Object,
            new ShipmentFactory(),
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentService>.Instance,
            inventoryService,
            notificationPublisher,
            statusHandler);

        // 1. Out-of-order backward transition (Shipped -> Processing) MUST be rejected without mutating Order.Status
        var backwardResult = await service.ProcessStatusUpdateAsync(new FulfilmentStatusUpdate
        {
            ProviderReference = "3PL-SHIPPED",
            ProviderStatus = "processing",
            MappedStatus = OrderStatus.Processing,
            StatusDate = DateTime.UtcNow
        });
        backwardResult.Success.ShouldBeTrue(); // Idempotent warning, not an unhandled crash
        backwardResult.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("cannot transition"));

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Orders.FindAsync(shippedOrder.Id))!.Status.ShouldBe(OrderStatus.Shipped);

        // 2. 3PL-initiated cancellation MUST transition to Cancelled and release ReservedStock back to 0
        var cancelResult = await service.ProcessStatusUpdateAsync(new FulfilmentStatusUpdate
        {
            ProviderReference = "3PL-CANCEL-ME",
            ProviderStatus = "cancelled",
            MappedStatus = OrderStatus.Cancelled,
            StatusDate = DateTime.UtcNow
        });
        cancelResult.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Orders.FindAsync(processingOrder.Id))!.Status.ShouldBe(OrderStatus.Cancelled);
        var pwAfterCancel = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == product.Id && pw.WarehouseId == warehouse.Id);
        pwAfterCancel.ReservedStock.ShouldBe(0);
        pwAfterCancel.Stock.ShouldBe(20);
    }
}
