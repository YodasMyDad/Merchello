using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.Fulfilment.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Fulfilment.Services;

/// <summary>
/// Integration tests for FulfilmentSyncService.
/// Tests product sync, inventory sync, and sync history queries.
/// </summary>
[Collection("Integration Tests")]
public class FulfilmentSyncServiceTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly TestDataBuilder _dataBuilder;
    private readonly TestFulfilmentProvider _testProvider;
    private readonly Mock<IMerchelloNotificationPublisher> _notificationPublisherMock;

    public FulfilmentSyncServiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _dataBuilder = _fixture.CreateDataBuilder();
        _testProvider = new TestFulfilmentProvider();
        _notificationPublisherMock = new Mock<IMerchelloNotificationPublisher>();
    }

    #region SyncProductsAsync Tests

    [Fact]
    public async Task SyncProductsAsync_ProviderNotFound_LogsFailure()
    {
        // Arrange - Create a config in the database so the FK constraint is satisfied,
        // but the mock returns null to simulate provider not being registered
        var config = _dataBuilder.CreateFulfilmentProviderConfiguration();
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = CreateSyncServiceWithoutProvider();

        // Act
        var result = await service.SyncProductsAsync(config.Id);

        // Assert
        result.Status.ShouldBe(FulfilmentSyncStatus.Failed);
        result.ErrorMessage!.ShouldContain("not found");
    }

    [Fact]
    public async Task SyncProductsAsync_ProviderDisabled_LogsFailure()
    {
        // Arrange
        var config = _dataBuilder.CreateFulfilmentProviderConfiguration(isEnabled: false);
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = CreateSyncServiceWithProvider(config, isEnabled: false);

        // Act
        var result = await service.SyncProductsAsync(config.Id);

        // Assert
        result.Status.ShouldBe(FulfilmentSyncStatus.Failed);
        result.ErrorMessage!.ShouldContain("disabled");
    }

    [Fact]
    public async Task SyncProductsAsync_NoProductsToSync_CompletesSuccessfully()
    {
        // Arrange
        var config = _dataBuilder.CreateFulfilmentProviderConfiguration();
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = CreateSyncServiceWithProvider(config);

        // Act
        var result = await service.SyncProductsAsync(config.Id);

        // Assert
        result.Status.ShouldBe(FulfilmentSyncStatus.Completed);
        result.ItemsProcessed.ShouldBe(0);
    }

    [Fact]
    public async Task SyncProductsAsync_WithProducts_SyncsToProvider()
    {
        // Arrange
        var config = _dataBuilder.CreateFulfilmentProviderConfiguration();
        var warehouse = _dataBuilder.CreateWarehouse();
        var product1 = _dataBuilder.CreateProduct("Physical Product 1", price: 29.99m);
        product1.CanPurchase = true;
        _dataBuilder.CreateProductWarehouse(product1, warehouse, stock: 100);
        var product2 = _dataBuilder.CreateProduct("Physical Product 2", price: 49.99m);
        product2.CanPurchase = true;
        _dataBuilder.CreateProductWarehouse(product2, warehouse, stock: 50);
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = CreateSyncServiceWithProvider(config);
        _testProvider.NextProductSyncResult = new FulfilmentSyncResult
        {
            Success = true,
            ItemsProcessed = 2,
            ItemsSucceeded = 2,
            ItemsFailed = 0
        };

        // Act
        var result = await service.SyncProductsAsync(config.Id);

        // Assert
        result.Status.ShouldBe(FulfilmentSyncStatus.Completed);
        result.ItemsProcessed.ShouldBe(2);
        result.ItemsSucceeded.ShouldBe(2);
        result.ItemsFailed.ShouldBe(0);

        // Verify provider was called with correct products
        _testProvider.SyncedProducts.ShouldNotBeEmpty();
        var syncedProducts = _testProvider.SyncedProducts.First().ToList();
        syncedProducts.Count.ShouldBe(2);
    }

    [Fact]
    public async Task SyncProductsAsync_ProviderFails_LogsFailure()
    {
        // Arrange
        var config = _dataBuilder.CreateFulfilmentProviderConfiguration();
        var product = _dataBuilder.CreateProduct("Test Product", price: 29.99m);
        product.CanPurchase = true;
        var warehouse = _dataBuilder.CreateWarehouse();
        _dataBuilder.CreateProductWarehouse(product, warehouse, stock: 100);
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = CreateSyncServiceWithProvider(config);
        _testProvider.NextProductSyncResult = new FulfilmentSyncResult
        {
            Success = false,
            ItemsProcessed = 1,
            ItemsSucceeded = 0,
            ItemsFailed = 1,
            Errors = ["Failed to sync product: API error"]
        };

        // Act
        var result = await service.SyncProductsAsync(config.Id);

        // Assert
        result.Status.ShouldBe(FulfilmentSyncStatus.Failed);
        result.ErrorMessage!.ShouldContain("API error");
    }

    [Fact]
    public async Task SyncProductsAsync_PersistsTerminalSyncLogValues()
    {
        // Arrange
        var config = _dataBuilder.CreateFulfilmentProviderConfiguration();
        var product = _dataBuilder.CreateProduct("Sync Product", price: 12.34m);
        product.CanPurchase = true;
        var warehouse = _dataBuilder.CreateWarehouse();
        _dataBuilder.CreateProductWarehouse(product, warehouse, stock: 25);
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = CreateSyncServiceWithProvider(config);
        _testProvider.NextProductSyncResult = new FulfilmentSyncResult
        {
            Success = false,
            ItemsProcessed = 1,
            ItemsSucceeded = 0,
            ItemsFailed = 1,
            Errors = ["Provider rejected product payload"]
        };

        // Act
        var result = await service.SyncProductsAsync(config.Id);

        // Assert in returned model
        result.Status.ShouldBe(FulfilmentSyncStatus.Failed);
        result.ItemsProcessed.ShouldBe(1);
        result.ItemsSucceeded.ShouldBe(0);
        result.ItemsFailed.ShouldBe(1);
        result.ErrorMessage.ShouldNotBeNull();
        result.CompletedAt.ShouldNotBeNull();

        // Assert persisted DB row reflects final terminal values
        var persisted = await _fixture.DbContext.FulfilmentSyncLogs
            .AsNoTracking()
            .FirstAsync(x => x.Id == result.Id);
        persisted.Status.ShouldBe(FulfilmentSyncStatus.Failed);
        persisted.ItemsProcessed.ShouldBe(1);
        persisted.ItemsSucceeded.ShouldBe(0);
        persisted.ItemsFailed.ShouldBe(1);
        persisted.ErrorMessage.ShouldNotBeNull();
        persisted.ErrorMessage!.ShouldContain("Provider rejected product payload");
        persisted.CompletedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task SyncProductsAsync_ProviderThrowsException_LogsFailure()
    {
        // Arrange
        var config = _dataBuilder.CreateFulfilmentProviderConfiguration();
        var product = _dataBuilder.CreateProduct("Test Product", price: 29.99m);
        product.CanPurchase = true;
        var warehouse = _dataBuilder.CreateWarehouse();
        _dataBuilder.CreateProductWarehouse(product, warehouse, stock: 100);
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = CreateSyncServiceWithProvider(config);
        _testProvider.ExceptionToThrow = new HttpRequestException("Network timeout");

        // Act
        var result = await service.SyncProductsAsync(config.Id);

        // Assert
        result.Status.ShouldBe(FulfilmentSyncStatus.Failed);
        result.ErrorMessage!.ShouldContain("Network timeout");
    }

    #endregion

    #region SyncInventoryAsync Tests

    [Fact]
    public async Task SyncInventoryAsync_ProviderReturnsLevels_UpdatesStock()
    {
        // Arrange
        var config = _dataBuilder.CreateFulfilmentProviderConfiguration();
        var warehouse = _dataBuilder.CreateWarehouse();
        _dataBuilder.AssignFulfilmentProviderToWarehouse(warehouse, config);
        var product = _dataBuilder.CreateProduct("Test Product", price: 29.99m);
        product.Sku = "TEST-SKU-001";
        _dataBuilder.CreateProductWarehouse(product, warehouse, stock: 50, trackStock: true);
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = CreateSyncServiceWithProvider(config);
        _testProvider.NextInventoryLevels =
        [
            new FulfilmentInventoryLevel { Sku = "TEST-SKU-001", AvailableQuantity = 75 }
        ];

        // Act
        var result = await service.SyncInventoryAsync(config.Id);

        // Assert
        result.Status.ShouldBe(FulfilmentSyncStatus.Completed);
        result.ItemsSucceeded.ShouldBe(1);

        // Verify stock was updated
        var productWarehouse = await _fixture.DbContext.ProductWarehouses
            .FirstOrDefaultAsync(pw => pw.ProductId == product.Id);
        productWarehouse!.Stock.ShouldBe(75);
    }

    /// <summary>
    /// Older versions linked a warehouse to the account of the store that was selected while saving. The link means the
    /// provider, and each store uses it through its own account or the global one.
    /// </summary>
    [Theory]
    [InlineData("global", false)]
    [InlineData("de", false)]
    [InlineData("global", true)]
    [InlineData("de", true)]
    public async Task Sync_WarehouseLinkedToTheAccountOfAnotherStore_BelongsToTheProvider(string account, bool hasWarehouseOfItsOwn)
    {
        var stores = new MerchelloStoreFactory();
        var uk = stores.CreateStore("uk", "UK", "GBP", "GB");
        var de = stores.CreateStore("de", "DE", "EUR", "DE");
        _fixture.DbContext.MerchelloStores.AddRange(uk, de);
        var ofUk = _dataBuilder.CreateFulfilmentProviderConfiguration();
        ofUk.StoreId = uk.Id;
        var synced = _dataBuilder.CreateFulfilmentProviderConfiguration();
        synced.StoreId = account == "de" ? de.Id : null;
        var shared = _dataBuilder.CreateWarehouse("Shared");
        _dataBuilder.AssignFulfilmentProviderToWarehouse(shared, ofUk);
        var product = AddProduct("SHARED", shared);
        AddProduct("BY-HAND", _dataBuilder.CreateWarehouse("Sent by hand"));
        if (hasWarehouseOfItsOwn)
        {
            var own = _dataBuilder.CreateWarehouse("Own");
            _dataBuilder.AssignFulfilmentProviderToWarehouse(own, synced);
            AddProduct("OWN", own);
        }

        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var service = CreateSyncServiceWithProvider(synced);
        _testProvider.NextInventoryLevels = [new FulfilmentInventoryLevel { Sku = "SHARED", AvailableQuantity = 75 }];

        await service.SyncInventoryAsync(synced.Id);
        await service.SyncProductsAsync(synced.Id);

        // An account with a warehouse of its own never answered for this one, so its numbers stay away from it
        var stock = await _fixture.DbContext.ProductWarehouses.AsNoTracking().SingleAsync(pw => pw.ProductId == product.Id);
        stock.Stock.ShouldBe(hasWarehouseOfItsOwn ? 50 : 75);
        _testProvider.SyncedProducts.ShouldHaveSingleItem().Select(p => p.Sku).ShouldBe([hasWarehouseOfItsOwn ? "OWN" : "SHARED"]);
    }

    [Fact]
    public async Task SyncInventoryAsync_AnnouncingTheStockFails_TheSyncStillSucceeds()
    {
        var config = _dataBuilder.CreateFulfilmentProviderConfiguration(inventorySyncMode: InventorySyncMode.Full);
        var warehouse = _dataBuilder.CreateWarehouse();
        _dataBuilder.AssignFulfilmentProviderToWarehouse(warehouse, config);
        var product = _dataBuilder.CreateProduct("Mug", price: 19.99m);
        product.Sku = "MUG";
        _dataBuilder.CreateProductWarehouse(product, warehouse, stock: 40, trackStock: true);
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        _notificationPublisherMock
            .Setup(p => p.PublishAsync(It.IsAny<StockAdjustedNotification>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The handler failed."));
        var service = CreateSyncServiceWithProvider(config);
        _testProvider.NextInventoryLevels = [new FulfilmentInventoryLevel { Sku = "MUG", AvailableQuantity = 75 }];

        var result = await service.SyncInventoryAsync(config.Id);

        result.Status.ShouldBe(FulfilmentSyncStatus.Completed);
        (result.ItemsSucceeded, result.ItemsFailed).ShouldBe((1, 0));
        (await _fixture.DbContext.ProductWarehouses.AsNoTracking().SingleAsync(pw => pw.ProductId == product.Id)).Stock.ShouldBe(75);
    }

    [Fact]
    public async Task SyncInventoryAsync_FullMode_PreservesReservedStock()
    {
        // Arrange
        var config = _dataBuilder.CreateFulfilmentProviderConfiguration(
            inventorySyncMode: InventorySyncMode.Full);
        var warehouse = _dataBuilder.CreateWarehouse();
        _dataBuilder.AssignFulfilmentProviderToWarehouse(warehouse, config);
        var product = _dataBuilder.CreateProduct("Reserved Product", price: 29.99m);
        product.Sku = "RESERVED-FULL-SKU";
        _dataBuilder.CreateProductWarehouse(product, warehouse, stock: 30, trackStock: true, reservedStock: 4);
        AddOrderAtProvider(product, warehouse, config, quantity: 4);
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = CreateSyncServiceWithProvider(config);
        _testProvider.NextInventoryLevels =
        [
            new FulfilmentInventoryLevel { Sku = "RESERVED-FULL-SKU", AvailableQuantity = 20 }
        ];

        // Act
        var result = await service.SyncInventoryAsync(config.Id);

        // Assert
        result.Status.ShouldBe(FulfilmentSyncStatus.Completed);
        var productWarehouse = await _fixture.DbContext.ProductWarehouses
            .AsNoTracking()
            .FirstAsync(pw => pw.ProductId == product.Id);
        productWarehouse.ReservedStock.ShouldBe(4);
        productWarehouse.Stock.ShouldBe(24);
    }

    /// <summary>
    /// The provider reports 10. It has already left out the 2 of an order it has, but it does not know about the 3 of an
    /// order that is still to be submitted: 7 are left to sell.
    /// </summary>
    [Theory]
    [InlineData(InventorySyncMode.Full)]
    [InlineData(InventorySyncMode.Delta)]
    public async Task SyncInventoryAsync_OrderTheProviderDoesNotHave_IsNotAddedToItsNumber(InventorySyncMode mode)
    {
        var config = _dataBuilder.CreateFulfilmentProviderConfiguration(inventorySyncMode: mode);
        var warehouse = _dataBuilder.CreateWarehouse();
        _dataBuilder.AssignFulfilmentProviderToWarehouse(warehouse, config);
        var product = _dataBuilder.CreateProduct("Shared Product", price: 19.99m);
        product.Sku = "UNSUBMITTED-SKU";
        _dataBuilder.CreateProductWarehouse(product, warehouse, stock: 40, trackStock: true, reservedStock: 5);
        AddOrderAtProvider(product, warehouse, config, quantity: 2);
        AddOrderAtProvider(product, warehouse, config, quantity: 3).FulfilmentProviderReference = null;
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var service = CreateSyncServiceWithProvider(config);
        _testProvider.NextInventoryLevels = [new FulfilmentInventoryLevel { Sku = "UNSUBMITTED-SKU", AvailableQuantity = 10 }];

        (await service.SyncInventoryAsync(config.Id)).Status.ShouldBe(FulfilmentSyncStatus.Completed);

        var stock = await _fixture.DbContext.ProductWarehouses.AsNoTracking().SingleAsync(pw => pw.ProductId == product.Id);
        stock.Stock.ShouldBe(12);
        (stock.Stock - stock.ReservedStock).ShouldBe(7);
    }

    [Fact]
    public async Task SyncInventoryAsync_DeltaMode_MaintainsReservedStockInvariant()
    {
        // Arrange
        var config = _dataBuilder.CreateFulfilmentProviderConfiguration(
            inventorySyncMode: InventorySyncMode.Delta);
        var warehouse = _dataBuilder.CreateWarehouse();
        _dataBuilder.AssignFulfilmentProviderToWarehouse(warehouse, config);
        var product = _dataBuilder.CreateProduct("Delta Product", price: 19.99m);
        product.Sku = "RESERVED-DELTA-SKU";
        _dataBuilder.CreateProductWarehouse(product, warehouse, stock: 40, trackStock: true, reservedStock: 6);
        AddOrderAtProvider(product, warehouse, config, quantity: 6);
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = CreateSyncServiceWithProvider(config);
        _testProvider.NextInventoryLevels =
        [
            new FulfilmentInventoryLevel { Sku = "RESERVED-DELTA-SKU", AvailableQuantity = 28 }
        ];

        // Act
        var result = await service.SyncInventoryAsync(config.Id);

        // Assert
        result.Status.ShouldBe(FulfilmentSyncStatus.Completed);
        var productWarehouse = await _fixture.DbContext.ProductWarehouses
            .AsNoTracking()
            .FirstAsync(pw => pw.ProductId == product.Id);
        productWarehouse.ReservedStock.ShouldBe(6);
        productWarehouse.Stock.ShouldBe(34); // available (28) + reserved (6)
    }

    [Fact]
    public async Task SyncInventoryAsync_NoInventoryLevels_CompletesSuccessfully()
    {
        // Arrange
        var config = _dataBuilder.CreateFulfilmentProviderConfiguration();
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = CreateSyncServiceWithProvider(config);
        _testProvider.NextInventoryLevels = [];

        // Act
        var result = await service.SyncInventoryAsync(config.Id);

        // Assert
        result.Status.ShouldBe(FulfilmentSyncStatus.Completed);
        result.ItemsProcessed.ShouldBe(0);
    }

    [Fact]
    public async Task SyncInventoryAsync_UnknownSku_SkipsWithoutError()
    {
        // Arrange
        var config = _dataBuilder.CreateFulfilmentProviderConfiguration();
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = CreateSyncServiceWithProvider(config);
        _testProvider.NextInventoryLevels =
        [
            new FulfilmentInventoryLevel { Sku = "NON-EXISTENT-SKU", AvailableQuantity = 100 }
        ];

        // Act
        var result = await service.SyncInventoryAsync(config.Id);

        // Assert
        result.Status.ShouldBe(FulfilmentSyncStatus.Completed);
        result.ItemsProcessed.ShouldBe(1);
        result.ItemsSucceeded.ShouldBe(0); // SKU not found
        result.ItemsFailed.ShouldBe(0); // Not an error, just skipped
    }

    [Fact]
    public async Task SyncInventoryAsync_StockTrackingDisabled_SkipsUpdate()
    {
        // Arrange
        var config = _dataBuilder.CreateFulfilmentProviderConfiguration();
        var warehouse = _dataBuilder.CreateWarehouse();
        _dataBuilder.AssignFulfilmentProviderToWarehouse(warehouse, config);
        var product = _dataBuilder.CreateProduct("Test Product", price: 29.99m);
        product.Sku = "NO-TRACK-SKU";
        _dataBuilder.CreateProductWarehouse(product, warehouse, stock: 50, trackStock: false); // Tracking disabled
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = CreateSyncServiceWithProvider(config);
        _testProvider.NextInventoryLevels =
        [
            new FulfilmentInventoryLevel { Sku = "NO-TRACK-SKU", AvailableQuantity = 999 }
        ];

        // Act
        var result = await service.SyncInventoryAsync(config.Id);

        // Assert
        result.Status.ShouldBe(FulfilmentSyncStatus.Completed);
        result.ItemsSucceeded.ShouldBe(1); // Processed but didn't need to update

        // Verify stock was NOT updated
        var productWarehouse = await _fixture.DbContext.ProductWarehouses
            .FirstOrDefaultAsync(pw => pw.ProductId == product.Id);
        productWarehouse!.Stock.ShouldBe(50); // Unchanged
    }

    #endregion

    #region GetSyncHistoryAsync Tests

    [Fact]
    public async Task GetSyncHistoryAsync_ReturnsLogsForProvider()
    {
        // Arrange
        var config1 = _dataBuilder.CreateFulfilmentProviderConfiguration(providerKey: "provider-1");
        var config2 = _dataBuilder.CreateFulfilmentProviderConfiguration(providerKey: "provider-2");
        _dataBuilder.CreateFulfilmentSyncLog(config1, FulfilmentSyncType.ProductsOut);
        _dataBuilder.CreateFulfilmentSyncLog(config1, FulfilmentSyncType.InventoryIn);
        _dataBuilder.CreateFulfilmentSyncLog(config2, FulfilmentSyncType.ProductsOut);
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = CreateSyncServiceWithoutProvider();
        var parameters = new FulfilmentSyncLogQueryParameters
        {
            ProviderConfigurationId = config1.Id,
            Page = 1,
            PageSize = 10
        };

        // Act
        var result = await service.GetSyncHistoryAsync(parameters);

        // Assert
        result.TotalItems.ShouldBe(2);
        result.Items.ShouldAllBe(log => log.ProviderConfigurationId == config1.Id);
    }

    [Fact]
    public async Task GetSyncHistoryAsync_FiltersBySyncType()
    {
        // Arrange
        var config = _dataBuilder.CreateFulfilmentProviderConfiguration();
        _dataBuilder.CreateFulfilmentSyncLog(config, FulfilmentSyncType.ProductsOut);
        _dataBuilder.CreateFulfilmentSyncLog(config, FulfilmentSyncType.InventoryIn);
        _dataBuilder.CreateFulfilmentSyncLog(config, FulfilmentSyncType.InventoryIn);
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = CreateSyncServiceWithoutProvider();
        var parameters = new FulfilmentSyncLogQueryParameters
        {
            SyncType = FulfilmentSyncType.InventoryIn,
            Page = 1,
            PageSize = 10
        };

        // Act
        var result = await service.GetSyncHistoryAsync(parameters);

        // Assert
        result.TotalItems.ShouldBe(2);
        result.Items.ShouldAllBe(log => log.SyncType == FulfilmentSyncType.InventoryIn);
    }

    [Fact]
    public async Task GetSyncHistoryAsync_FiltersByStatus()
    {
        // Arrange
        var config = _dataBuilder.CreateFulfilmentProviderConfiguration();
        _dataBuilder.CreateFulfilmentSyncLog(config, status: FulfilmentSyncStatus.Completed);
        _dataBuilder.CreateFulfilmentSyncLog(config, status: FulfilmentSyncStatus.Failed, errorMessage: "Error");
        _dataBuilder.CreateFulfilmentSyncLog(config, status: FulfilmentSyncStatus.Completed);
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = CreateSyncServiceWithoutProvider();
        var parameters = new FulfilmentSyncLogQueryParameters
        {
            Status = FulfilmentSyncStatus.Failed,
            Page = 1,
            PageSize = 10
        };

        // Act
        var result = await service.GetSyncHistoryAsync(parameters);

        // Assert
        result.TotalItems.ShouldBe(1);
        result.Items.First().Status.ShouldBe(FulfilmentSyncStatus.Failed);
    }

    [Fact]
    public async Task GetSyncHistoryAsync_PaginatesCorrectly()
    {
        // Arrange
        var config = _dataBuilder.CreateFulfilmentProviderConfiguration();
        for (int i = 0; i < 15; i++)
        {
            _dataBuilder.CreateFulfilmentSyncLog(config);
        }
        await _dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var service = CreateSyncServiceWithoutProvider();
        var parameters = new FulfilmentSyncLogQueryParameters
        {
            Page = 2,
            PageSize = 10
        };

        // Act
        var result = await service.GetSyncHistoryAsync(parameters);

        // Assert
        result.TotalItems.ShouldBe(15);
        result.TotalPages.ShouldBe(2);
        result.Items.Count().ShouldBe(5); // Second page with 5 remaining items
    }

    #endregion

    #region Helper Methods

    private Order AddOrderAtProvider(Product product, Warehouse warehouse, FulfilmentProviderConfiguration config, int quantity)
    {
        var order = _dataBuilder.CreateOrder(_dataBuilder.CreateInvoice(), warehouse, status: OrderStatus.Processing);
        order.FulfilmentProviderConfigurationId = config.Id;
        order.FulfilmentProviderReference = $"REF-{order.Id:N}";
        _dataBuilder.CreateLineItem(order, product, quantity: quantity);
        return order;
    }

    private Product AddProduct(string sku, Warehouse warehouse)
    {
        var product = _dataBuilder.CreateProduct(sku, price: 10m);
        product.Sku = sku;
        product.CanPurchase = true;
        _dataBuilder.CreateProductWarehouse(product, warehouse, stock: 50, trackStock: true);
        return product;
    }

    private IFulfilmentSyncService CreateSyncServiceWithoutProvider()
    {
        var providerManagerMock = new Mock<IFulfilmentProviderManager>();
        providerManagerMock
            .Setup(x => x.GetConfiguredProviderAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RegisteredFulfilmentProvider?)null);

        return new FulfilmentSyncService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            providerManagerMock.Object,
            _notificationPublisherMock.Object,
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentSyncService>.Instance);
    }

    private IFulfilmentSyncService CreateSyncServiceWithProvider(
        FulfilmentProviderConfiguration config,
        bool isEnabled = true)
    {
        _testProvider.Reset();

        config.IsEnabled = isEnabled;
        var registeredProvider = new RegisteredFulfilmentProvider(_testProvider, config);

        var providerManagerMock = new Mock<IFulfilmentProviderManager>();
        providerManagerMock
            .Setup(x => x.GetConfiguredProviderAsync(config.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registeredProvider);

        return new FulfilmentSyncService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            providerManagerMock.Object,
            _notificationPublisherMock.Object,
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentSyncService>.Instance);
    }

    #endregion
}
