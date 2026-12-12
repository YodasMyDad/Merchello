using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// CC-5: order/invoice cancellation (under InvoicePaymentLocks) and shipment creation (under OrderShipmentLocks)
/// do not share an in-process lock, so on SQL Server their write transactions interleave. Cancellation must base
/// its stock release and Preparing-shipment handling on the shipments that exist when its status claim succeeds,
/// and shipment creation must never persist over an order status it did not read.
/// <para>
/// The SQLite test database (BEGIN IMMEDIATE, shared cache) cannot commit a second writer while a write
/// transaction is open, so the competing write is injected from a mocked <see cref="IOrderStatusHandler"/>
/// callback, between the victim's read and its guarded write, through a nested scope of the same transaction.
/// It bypasses the victim's change tracker exactly like a commit from another node would.
/// </para>
/// </summary>
[Collection("Integration Tests")]
public class PostAuditCancelVersusShipmentRaceTests : IClassFixture<ServiceTestFixture>
{
    private const int InitialStock = 20;
    private const int QuantityA = 2;
    private const int QuantityB = 3;
    private const string CancelledOrderError = "Cannot create shipment for cancelled order";

    private readonly ServiceTestFixture _fixture;

    public PostAuditCancelVersusShipmentRaceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task CC5_CancelOrder_WhenShipmentIsCommittedBetweenReadAndStatusClaim_CancelsThatShipmentAndNeverDoubleReleasesStock()
    {
        var seed = await SeedTwoLineOrderAsync(OrderStatus.Processing);
        var injected = false;
        // Call 1 is the read-only pre-check; call 2 runs inside the write scope after the tracked order was loaded.
        var statusHandler = CreateStatusHandlerInjectingOnCall(OrderStatus.Cancelled, injectOnCall: 2, async order =>
        {
            await CommitCompetingPreparingShipmentForLineAAsync(seed, order);
            injected = true;
        });

        var result = await CreateInvoiceService(statusHandler.Object).CancelOrderAsync(seed.Order.Id, "Customer request");

        injected.ShouldBeTrue("the competing shipment must be committed between cancel's read and its status claim");
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        await AssertCompetingShipmentHandledAsync(seed);
    }

    [Fact]
    public async Task CC5_CancelInvoice_WhenShipmentIsCommittedBetweenReadAndStatusClaim_CancelsThatShipmentAndNeverDoubleReleasesStock()
    {
        var seed = await SeedTwoLineOrderAsync(OrderStatus.Processing);
        var injected = false;
        // Invoice cancellation only consults the status handler inside its write scope.
        var statusHandler = CreateStatusHandlerInjectingOnCall(OrderStatus.Cancelled, injectOnCall: 1, async order =>
        {
            await CommitCompetingPreparingShipmentForLineAAsync(seed, order);
            injected = true;
        });

        var result = await CreateInvoiceService(statusHandler.Object).CancelInvoiceAsync(new CancelInvoiceParameters
        {
            InvoiceId = seed.Order.InvoiceId,
            Reason = "Customer request"
        });

        injected.ShouldBeTrue("the competing shipment must be committed between cancel's read and its status claim");
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        await AssertCompetingShipmentHandledAsync(seed);
    }

    [Fact]
    public async Task CC5_CreateShipment_WhenOrderIsCancelledBetweenReadAndSave_ReturnsCancelledOrderErrorAndLeavesStockUntouched()
    {
        var seed = await SeedTwoLineOrderAsync(OrderStatus.ReadyToFulfill);
        var injected = false;
        var statusHandler = CreateStatusHandlerInjectingOnCall(OrderStatus.Processing, injectOnCall: 1, async _ =>
        {
            await CommitCompetingCancellationAsync(seed);
            injected = true;
        });
        var inventory = new PostAuditRequestAbortingInventoryService(_fixture.GetService<IInventoryService>());

        var result = await CreateShipmentService(inventory, statusHandler.Object).CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = seed.Order.Id,
            LineItems = new Dictionary<Guid, int>
            {
                [seed.LineA.Id] = QuantityA,
                [seed.LineB.Id] = QuantityB
            }
        });

        injected.ShouldBeTrue("the competing cancellation must be committed between the shipment write scope's read and its save");
        result.Success.ShouldBeFalse("a shipment must never be persisted against an order that was cancelled mid-flight");
        result.Messages.Select(m => m.Message).ShouldContain(CancelledOrderError);
        await AssertShipmentWriteAbortedAsync(seed, inventory);
    }

    [Fact]
    public async Task CC5_CreateShipmentsFromOrder_WhenOrderIsCancelledBetweenReadAndSave_RejectsWithCancelledOrderErrorAndLeavesStockUntouched()
    {
        var seed = await SeedTwoLineOrderAsync(OrderStatus.ReadyToFulfill);
        var injected = false;
        var statusHandler = CreateStatusHandlerInjectingOnCall(OrderStatus.Processing, injectOnCall: 1, async _ =>
        {
            await CommitCompetingCancellationAsync(seed);
            injected = true;
        });
        var inventory = new PostAuditRequestAbortingInventoryService(_fixture.GetService<IInventoryService>());

        var exception = await Should.ThrowAsync<InvalidOperationException>(() =>
            CreateShipmentService(inventory, statusHandler.Object).CreateShipmentsFromOrderAsync(
                new CreateShipmentsParameters { OrderId = seed.Order.Id }));

        injected.ShouldBeTrue("the competing cancellation must be committed between the shipment write scope's read and its save");
        exception.Message.ShouldBe(CancelledOrderError);
        await AssertShipmentWriteAbortedAsync(seed, inventory);
    }

    /// <summary>
    /// Another writer creates a Preparing shipment for line A and allocates its stock (reservation -> deducted).
    /// The victim's already-loaded order graph never learns about it, exactly as with a commit from another node.
    /// </summary>
    private async Task CommitCompetingPreparingShipmentForLineAAsync(SeededOrder seed, Order trackedOrder)
    {
        var sourceLine = trackedOrder.LineItems!.Single(li => li.Id == seed.LineA.Id);
        var shipment = new ShipmentFactory().Create(
            trackedOrder,
            seed.Warehouse.Id,
            new Address(),
            [LineItemFactory.CreateShipmentTrackingLineItem(sourceLine, QuantityA)]);
        shipment.Status = ShipmentStatus.Preparing;

        using var competingScope = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        await competingScope.ExecuteWithContextAsync<bool>(async db =>
        {
            db.Shipments.Add(shipment);
            await db.SaveChangesAsync();
            await db.ProductWarehouses
                .Where(pw => pw.ProductId == seed.ProductA.Id && pw.WarehouseId == seed.Warehouse.Id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(pw => pw.Stock, pw => pw.Stock - QuantityA)
                    .SetProperty(pw => pw.ReservedStock, pw => pw.ReservedStock - QuantityA));

            db.Entry(shipment).State = EntityState.Detached;
            trackedOrder.Shipments?.Remove(shipment);
            return true;
        });
        competingScope.Complete();
    }

    /// <summary>
    /// Another writer cancels the order. Written straight to the row so the victim's tracked order keeps the
    /// status it read, exactly as with a commit from another node.
    /// </summary>
    private async Task CommitCompetingCancellationAsync(SeededOrder seed)
    {
        using var competingScope = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        await competingScope.ExecuteWithContextAsync(async db =>
            await db.Orders
                .Where(o => o.Id == seed.Order.Id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(o => o.Status, OrderStatus.Cancelled)
                    .SetProperty(o => o.CancelledDate, DateTime.UtcNow)));
        competingScope.Complete();
    }

    private async Task AssertCompetingShipmentHandledAsync(SeededOrder seed)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Orders.AsNoTracking().SingleAsync(o => o.Id == seed.Order.Id)).Status
            .ShouldBe(OrderStatus.Cancelled);

        var shipment = await _fixture.DbContext.Shipments.AsNoTracking().SingleAsync(s => s.OrderId == seed.Order.Id);
        shipment.Status.ShouldBe(ShipmentStatus.Cancelled, "a live shipment must never survive on a cancelled order");

        // Line A: its allocation is reversed exactly once and its (already consumed) reservation is not released again.
        // Line B: its reservation is released.
        await AssertStockAsync(seed.ProductA, seed.Warehouse, InitialStock, 0);
        await AssertStockAsync(seed.ProductB, seed.Warehouse, InitialStock, 0);
    }

    private async Task AssertShipmentWriteAbortedAsync(SeededOrder seed, PostAuditRequestAbortingInventoryService inventory)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Shipments.AsNoTracking().AnyAsync(s => s.OrderId == seed.Order.Id)).ShouldBeFalse();

        // The aborted write scope also rolls back the injected cancellation (it shares the transaction here), so the
        // order is back to the status the shipment writer read; what matters is that Processing was never persisted.
        (await _fixture.DbContext.Orders.AsNoTracking().SingleAsync(o => o.Id == seed.Order.Id)).Status
            .ShouldBe(OrderStatus.ReadyToFulfill);

        inventory.CountOf(nameof(IInventoryService.AllocateStockAsync)).ShouldBe(0);
        await AssertStockAsync(seed.ProductA, seed.Warehouse, InitialStock, QuantityA);
        await AssertStockAsync(seed.ProductB, seed.Warehouse, InitialStock, QuantityB);
    }

    /// <summary>
    /// Real status handler, except that the <paramref name="injectOnCall"/>-th transition check towards
    /// <paramref name="targetStatus"/> first runs <paramref name="competingWrite"/> with the order it was handed.
    /// </summary>
    private Mock<IOrderStatusHandler> CreateStatusHandlerInjectingOnCall(
        OrderStatus targetStatus,
        int injectOnCall,
        Func<Order, Task> competingWrite)
    {
        var real = _fixture.GetService<IOrderStatusHandler>();
        var calls = 0;
        var handler = new Mock<IOrderStatusHandler>();
        handler
            .Setup(h => h.CanTransitionAsync(It.IsAny<Order>(), It.IsAny<OrderStatus>(), It.IsAny<CancellationToken>()))
            .Returns(async (Order order, OrderStatus newStatus, CancellationToken token) =>
            {
                if (newStatus == targetStatus && ++calls == injectOnCall)
                {
                    await competingWrite(order);
                }

                return await real.CanTransitionAsync(order, newStatus, token);
            });
        handler
            .Setup(h => h.OnStatusChangingAsync(It.IsAny<Order>(), It.IsAny<OrderStatus>(), It.IsAny<OrderStatus>(), It.IsAny<CancellationToken>()))
            .Returns((Order order, OrderStatus oldStatus, OrderStatus newStatus, CancellationToken token) =>
                real.OnStatusChangingAsync(order, oldStatus, newStatus, token));
        handler
            .Setup(h => h.OnStatusChangedAsync(It.IsAny<Order>(), It.IsAny<OrderStatus>(), It.IsAny<OrderStatus>(), It.IsAny<CancellationToken>()))
            .Returns((Order order, OrderStatus oldStatus, OrderStatus newStatus, CancellationToken token) =>
                real.OnStatusChangedAsync(order, oldStatus, newStatus, token));
        return handler;
    }

    private ShipmentService CreateShipmentService(IInventoryService inventoryService, IOrderStatusHandler statusHandler) =>
        new(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            inventoryService,
            statusHandler,
            _fixture.GetService<IProductService>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            new ShipmentFactory(),
            NullLogger<ShipmentService>.Instance);

    private InvoiceService CreateInvoiceService(IOrderStatusHandler statusHandler) =>
        new(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IShippingService>(),
            _fixture.GetService<IShippingCostResolver>(),
            _fixture.GetService<IShippingProviderManager>(),
            _fixture.GetService<IInventoryService>(),
            statusHandler,
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICustomerService>(),
            new Lazy<ICheckoutDiscountService>(() => _fixture.GetService<ICheckoutDiscountService>()),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IExchangeRateCache>(),
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<ILineItemService>(),
            _fixture.GetService<IDiscountService>(),
            _fixture.GetService<ITaxProviderManager>(),
            _fixture.GetService<InvoiceFactory>(),
            _fixture.GetService<OrderFactory>(),
            _fixture.GetService<LineItemFactory>(),
            _fixture.GetService<AddressFactory>(),
            _fixture.GetService<IOptions<MerchelloSettings>>(),
            NullLogger<InvoiceService>.Instance,
            taxOrchestrationService: _fixture.GetService<ITaxOrchestrationService>(),
            storeSettingsService: _fixture.GetService<IMerchelloStoreSettingsService>(),
            discountEngine: _fixture.GetService<IDiscountEngine>(),
            taxService: _fixture.GetService<ITaxService>());

    private async Task<SeededOrder> SeedTwoLineOrderAsync(OrderStatus status)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("CC5 WH", "GB");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse);
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var productType = builder.CreateProductType("Simple", "simple");
        var rootA = builder.CreateProductRoot("CC5 Root A", taxGroup, productType);
        var productA = builder.CreateProduct("CC5 Product A", rootA, 10m);
        var rootB = builder.CreateProductRoot("CC5 Root B", taxGroup, productType);
        var productB = builder.CreateProduct("CC5 Product B", rootB, 10m);
        builder.AddWarehouseToProductRoot(rootA, warehouse);
        builder.AddWarehouseToProductRoot(rootB, warehouse);
        builder.CreateProductWarehouse(productA, warehouse, stock: InitialStock, trackStock: true, reservedStock: 0);
        builder.CreateProductWarehouse(productB, warehouse, stock: InitialStock, trackStock: true, reservedStock: 0);

        var invoice = builder.CreateInvoice(total: 50m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, status);
        var lineA = builder.CreateLineItem(order, productA, quantity: QuantityA, amount: 10m);
        var lineB = builder.CreateLineItem(order, productB, quantity: QuantityB, amount: 10m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var inventoryService = _fixture.GetService<IInventoryService>();
        (await inventoryService.ReserveStockAsync(productA.Id, warehouse.Id, QuantityA)).ResultObject.ShouldBeTrue();
        (await inventoryService.ReserveStockAsync(productB.Id, warehouse.Id, QuantityB)).ResultObject.ShouldBeTrue();
        await AssertStockAsync(productA, warehouse, InitialStock, QuantityA);
        await AssertStockAsync(productB, warehouse, InitialStock, QuantityB);

        return new SeededOrder(order, lineA, lineB, productA, productB, warehouse);
    }

    private async Task AssertStockAsync(Product product, Warehouse warehouse, int expectedStock, int expectedReserved)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        var row = await _fixture.DbContext.ProductWarehouses
            .AsNoTracking()
            .SingleAsync(pw => pw.ProductId == product.Id && pw.WarehouseId == warehouse.Id);
        row.Stock.ShouldBe(expectedStock, $"Stock of {product.Name}");
        row.ReservedStock.ShouldBe(expectedReserved, $"ReservedStock of {product.Name}");
    }

    private sealed record SeededOrder(
        Order Order,
        LineItem LineA,
        LineItem LineB,
        Product ProductA,
        Product ProductB,
        Warehouse Warehouse);
}
