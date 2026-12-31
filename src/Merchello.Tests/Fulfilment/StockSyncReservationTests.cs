using System.Data.Common;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Products.Factories;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Tests.Fulfilment.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// A provider reports what is free after the orders it knows. There are 10 on the shelf, and an order has 3 of them. The
/// stock must stay right whatever happens to that order while the list is read.
/// </summary>
[Collection("Integration Tests")]
public class StockSyncReservationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private FulfilmentProviderConfiguration _configuration = null!;
    private Guid _productId;
    private Guid _orderId;
    private Guid _lineId;

    public StockSyncReservationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    /// <summary>
    /// A store row without its own account sends its orders to the global one, so the provider has left them out of its
    /// number. An order at a store's own account is not in it.
    /// </summary>
    [Theory]
    [InlineData(null, InventorySyncMode.Full, 10)]
    [InlineData("global account", InventorySyncMode.Full, 10)]
    [InlineData("global account", InventorySyncMode.Delta, 10)]
    [InlineData("own account", InventorySyncMode.Full, 7)]
    [InlineData("own account", InventorySyncMode.Delta, 7)]
    public async Task OrderOfAStore_CountsAtTheAccountThatHasIt(string? storeRow, InventorySyncMode mode, int expected)
    {
        await SeedAsync(mode, isSubmitted: true);
        if (storeRow != null)
        {
            var harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment, OtherPackageFulfilmentProvider.Alias);
            var store = await harness.CreateStoreAsync("uk");
            var rowId = await harness.SeedRowAsync(store.Id, new Dictionary<string, string> { ["apiKey"] = "UK" });
            if (storeRow == "global account")
            {
                await harness.ChangeRowAsync(rowId, row => row.SettingsJson = StoredProviderSettings.ToJson(StoredProviderSettingsChoice.Global));
            }

            await _fixture.DbContext.Orders.ExecuteUpdateAsync(s => s
                .SetProperty(o => o.StoreId, store.Id)
                .SetProperty(o => o.FulfilmentProviderConfigurationId, rowId));
        }

        await SyncAsync(() => Task.FromResult(7));

        (await StockAsync()).ShouldBe((expected, 3));
    }

    /// <summary>Nobody can tell whether the list still had the order. Both numbers mean the same stock.</summary>
    [Theory]
    [InlineData(InventorySyncMode.Full, 10)]
    [InlineData(InventorySyncMode.Full, 7)]
    [InlineData(InventorySyncMode.Delta, 10)]
    [InlineData(InventorySyncMode.Delta, 7)]
    public async Task OrderIsSubmittedWhileTheListIsRead(InventorySyncMode mode, int reported)
    {
        await SeedAsync(mode, isSubmitted: false);

        await SyncAsync(async () =>
        {
            await using var db = _fixture.CreateDbContext();
            await db.Orders.ExecuteUpdateAsync(s => s
                .SetProperty(o => o.FulfilmentProviderReference, "REF-1")
                .SetProperty(o => o.FulfilmentSubmittedAt, DateTime.UtcNow));
            return reported;
        });

        (await StockAsync()).ShouldBe((10, 3));
    }

    [Theory]
    [InlineData(InventorySyncMode.Full, 10)]
    [InlineData(InventorySyncMode.Full, 7)]
    [InlineData(InventorySyncMode.Delta, 10)]
    [InlineData(InventorySyncMode.Delta, 7)]
    public async Task OrderIsCancelledWhileTheListIsRead(InventorySyncMode mode, int reported)
    {
        await SeedAsync(mode, isSubmitted: true);

        await SyncAsync(async () =>
        {
            await _fixture.GetService<IInvoiceService>().CancelOrderAsync(_orderId, "test");
            return reported;
        });

        (await StockAsync()).ShouldBe((10, 0));
    }

    [Fact]
    public async Task OrderIsShippedWhileTheListIsRead()
    {
        await SeedAsync(InventorySyncMode.Full, isSubmitted: true);

        await SyncAsync(async () =>
        {
            (await _fixture.GetService<IShipmentService>().CreateShipmentAsync(new CreateShipmentParameters
            {
                OrderId = _orderId,
                LineItems = new Dictionary<Guid, int> { [_lineId] = 3 },
                MarkAsShipped = true
            })).Success.ShouldBeTrue();
            return 7;
        });

        (await StockAsync()).ShouldBe((7, 0));
    }

    /// <summary>Goods that really went missing are not explained by an order that came in meanwhile.</summary>
    [Fact]
    public async Task OrderIsSubmittedWhileTheListIsRead_AndGoodsAreMissing()
    {
        await SeedAsync(InventorySyncMode.Full, isSubmitted: false);

        await SyncAsync(async () =>
        {
            await _fixture.DbContext.Orders.ExecuteUpdateAsync(s => s.SetProperty(o => o.FulfilmentProviderReference, "REF-1"));
            return 2;
        });

        (await StockAsync()).ShouldBe((5, 3));
    }

    /// <summary>
    /// The reservations are read before the stock record is locked. The order leaves in between, so they are out of date.
    /// </summary>
    [Fact]
    public async Task OrderIsShippedAfterTheReservationsWereRead_TheyAreReadAgain()
    {
        await SeedAsync(InventorySyncMode.Full, isSubmitted: true);
        var shipOnce = new OnFirstInvoiceQuery(async () =>
        {
            await using var db = _fixture.CreateDbContext();
            (await db.Orders.SingleAsync()).Status = OrderStatus.Shipped;
            var row = await db.ProductWarehouses.SingleAsync();
            (row.Stock, row.ReservedStock) = (7, 0);
            await db.SaveChangesAsync();
        });

        await SyncAsync(() => Task.FromResult(7), InterceptedScopeProviderFactory.Create(_fixture, shipOnce));

        shipOnce.HasRun.ShouldBeTrue();
        (await StockAsync()).ShouldBe((7, 0));
    }

    /// <summary>With many products and open orders, reading the orders for each product takes far too long.</summary>
    [Fact]
    public async Task ManyProducts_TheOrdersAreReadOnce()
    {
        const int Products = 20;
        await SeedAsync(InventorySyncMode.Full, isSubmitted: true);
        var data = _fixture.CreateDataBuilder();
        var warehouse = await _fixture.DbContext.Warehouses.SingleAsync();
        for (var i = 0; i < Products; i++)
        {
            var product = data.CreateProduct($"P{i}", price: 10m);
            product.Sku = $"SKU-{i}";
            data.CreateProductWarehouse(product, warehouse, stock: 10, trackStock: true);
        }

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var queries = new QueryCountingInterceptor();

        await SyncAsync(
            () => Task.FromResult(5),
            InterceptedScopeProviderFactory.Create(_fixture, queries),
            Enumerable.Range(0, Products).Select(i => $"SKU-{i}"));

        (await _fixture.DbContext.ProductWarehouses.CountAsync(pw => pw.Stock == 5)).ShouldBe(Products);
        queries.Count.ShouldBeLessThan(3 * Products);
    }

    private async Task SeedAsync(InventorySyncMode mode, bool isSubmitted)
    {
        var data = _fixture.CreateDataBuilder();
        _configuration = data.CreateFulfilmentProviderConfiguration(OtherPackageFulfilmentProvider.Alias, "3PL", inventorySyncMode: mode);
        var warehouse = data.CreateWarehouse();
        data.AssignFulfilmentProviderToWarehouse(warehouse, _configuration);
        var product = data.CreateProduct("A", price: 10m);
        product.Sku = "SKU-A";
        data.CreateProductWarehouse(product, warehouse, stock: 10, trackStock: true, reservedStock: 3);
        var order = data.CreateOrder(data.CreateInvoice(), warehouse, status: OrderStatus.Processing);
        order.FulfilmentProviderConfigurationId = _configuration.Id;
        order.FulfilmentProviderReference = isSubmitted ? "REF-1" : null;
        _lineId = data.CreateLineItem(order, product, quantity: 3).Id;
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        (_productId, _orderId) = (product.Id, order.Id);
    }

    private async Task SyncAsync(
        Func<Task<int>> readAvailable,
        IEFCoreScopeProvider<MerchelloDbContext>? scopes = null,
        IEnumerable<string>? otherSkus = null)
    {
        var real = new OtherPackageFulfilmentProvider();
        var provider = new Mock<IFulfilmentProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new FulfilmentProviderMetadata
        {
            Key = OtherPackageFulfilmentProvider.Alias,
            DisplayName = "3PL",
            SupportsInventorySync = true
        });
        provider.Setup(p => p.GetConfigurationFieldsAsync(It.IsAny<CancellationToken>())).Returns(() => real.GetConfigurationFieldsAsync());
        provider.Setup(p => p.GetInventoryLevelsAsync(It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                var available = await readAvailable();
                return (otherSkus ?? []).Append("SKU-A")
                    .Select(sku => new FulfilmentInventoryLevel { Sku = sku, AvailableQuantity = available })
                    .ToList();
            });
        var providers = new Mock<IFulfilmentProviderManager>();
        providers.Setup(m => m.GetConfiguredProviderAsync(_configuration.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(provider.Object, _configuration));

        var log = await new FulfilmentSyncService(
            scopes ?? _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            providers.Object,
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentSyncService>.Instance,
            new InventoryMovementFactory(),
            _fixture.GetService<IStoreContext>()).SyncInventoryAsync(_configuration.Id);

        log.Status.ShouldBe(FulfilmentSyncStatus.Completed, log.ErrorMessage);
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<(int Stock, int Reserved)> StockAsync()
    {
        await using var db = _fixture.CreateDbContext();
        var row = await db.ProductWarehouses.AsNoTracking().SingleAsync(pw => pw.ProductId == _productId);
        return (row.Stock, row.ReservedStock);
    }
    /// <summary>Invoices are read right after the orders.</summary>
    private sealed class OnFirstInvoiceQuery(Func<Task> action) : DbCommandInterceptor
    {
        public bool HasRun { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (!HasRun && command.CommandText.Contains("merchelloInvoices"))
            {
                HasRun = true;
                await action();
            }

            return result;
        }
    }
}
