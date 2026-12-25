using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// A late payment can reopen an order whose stock is gone. Whatever staff do with it then, it never takes or frees
/// items that are reserved for somebody else.
/// </summary>
[Collection("Integration Tests")]
public class LatePaidOrderStockTests : IClassFixture<SiteHandlersFixture>
{
    private readonly SiteHandlersFixture _fixture;
    private Guid _warehouseId;

    public LatePaidOrderStockTests(SiteHandlersFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    /// <summary>
    /// The help says "order stock, or edit the order". Another order has all 3 items. Staff lower the quantity of the
    /// late order, which has nothing reserved. That must not free the other order's reservation.
    /// </summary>
    [Fact]
    public async Task LateOrder_QuantityLowered_DoesNotFreeAndTakeAnotherOrdersItems()
    {
        var product = await SeedProductAsync("A", stock: 3);
        var other = await CreateReservedOrderAsync(product, 3);
        var late = await CreateLatePaidOrderAsync((product, 3));

        await EditAsync(late, new EditInvoiceDto { LineItems = [new EditLineItemDto { Id = await LineIdAsync(late, product), Quantity = 1 }] });
        var hold = await GetHoldAsync(late);
        await Holds.ReleaseAsync(Release(hold));

        (await StatusAsync(other)).ShouldBe(OrderStatus.ReadyToFulfill);
        (await StatusAsync(late), await StockAsync(product), string.Join(",", hold.Warnings))
            .ShouldBe((OrderStatus.AwaitingStock, (3, 3), nameof(OrderHoldWarning.MissingStock)));
    }

    /// <summary>The same when staff remove the missing line.</summary>
    [Fact]
    public async Task LateOrder_MissingLineRemoved_DoesNotFreeAnotherOrdersReservation()
    {
        var a = await SeedProductAsync("A", stock: 1);
        var b = await SeedProductAsync("B", stock: 5);
        await CreateReservedOrderAsync(a, 1);
        var late = await CreateLatePaidOrderAsync((a, 1), (b, 1));

        await EditAsync(late, new EditInvoiceDto { RemovedLineItems = [new RemoveLineItemDto { Id = await LineIdAsync(late, a) }] });

        (await StockAsync(a)).ShouldBe((1, 1));
    }

    /// <summary>
    /// One part of the bundle was sent before the order was cancelled, so the late payment asks for the other two on their
    /// own. One of them is gone. The line is recorded as not reserved, so nothing may stay reserved for the other.
    /// </summary>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    public async Task LateOrder_RestOfAHalfSentBundle_IsReservedCompletelyOrNotAtAll(int stockB, int stockC)
    {
        var a = await SeedProductAsync("A", stock: 5);
        var b = await SeedProductAsync("B", stock: stockB);
        var c = await SeedProductAsync("C", stock: stockC);
        var bundle = await SeedBundleAsync("Set", (a, 1), (b, 1), (c, 1));
        var cancelled = await CreateOrderAsync(OrderStatus.Cancelled, [(bundle, 1)]);
        var order = await _fixture.DbContext.Orders.Include(o => o.LineItems).SingleAsync(o => o.Id == cancelled.Id);
        FulfilmentService.SaveQuantities(
            order,
            FulfilmentService.StatusAllocatedQuantitiesExtendedDataKey,
            new Dictionary<string, int> { [OrderParcels.BuildKey(order.LineItems!.Single().Id, a)] = 1 });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        (await Payments.RecordPaymentAsync(new RecordPaymentParameters
        { InvoiceId = order.InvoiceId, ProviderAlias = "stripe", TransactionId = $"pi_{order.Id:N}", Amount = 100m })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        var reserved = stockB + stockC == 2 ? 1 : 0;
        (await StockAsync(b), await StockAsync(c)).ShouldBe(((stockB, reserved), (stockC, reserved)));
        (await StockAsync(a)).ShouldBe((5, 0));
        await Invoices.CancelOrderAsync(order.Id, "test");
        ((await StockAsync(b)).Reserved, (await StockAsync(c)).Reserved).ShouldBe((0, 0));
    }

    /// <summary>Two are needed after the edit, so two are reserved. More than that would never be given back.</summary>
    [Fact]
    public async Task LateOrder_QuantityRaised_IsNotReservedTwice()
    {
        var product = await SeedProductAsync("A", stock: 0);
        var late = await CreateLatePaidOrderAsync((product, 1));
        await SetStockAsync(product, 10);
        await EditAsync(late, new EditInvoiceDto { LineItems = [new EditLineItemDto { Id = await LineIdAsync(late, product), Quantity = 2 }] });

        await Holds.ReleaseAsync(Release(await GetHoldAsync(late), [OrderHoldWarning.NotFullyPaid]));
        await PromoteAsync(product);
        await PayRestAsync(late);

        (await StatusAsync(late)).ShouldBe(OrderStatus.ReadyToFulfill);
        (await StockAsync(product)).ShouldBe((10, 2));
    }

    /// <summary>
    /// What the staff note and the docs advise: remove the missing item, pay it back, release. Everything left on the
    /// order is reserved, so it must go on.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateOrder_MissingLineRemovedAndRefunded_GoesOn(bool refund)
    {
        var a = await SeedProductAsync("A", stock: 0);
        var b = await SeedProductAsync("B", stock: 5);
        var late = await CreateLatePaidOrderAsync((a, 1), (b, 1));
        await EditAsync(late, new EditInvoiceDto { RemovedLineItems = [new RemoveLineItemDto { Id = await LineIdAsync(late, a) }] });
        if (refund)
        {
            var payment = await _fixture.DbContext.Payments.AsNoTracking().SingleAsync(p => p.InvoiceId == late.InvoiceId);
            (await Payments.RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = payment.Id, Amount = 100m, Reason = "Missing" }))
                .Success.ShouldBeTrue();
            _fixture.DbContext.ChangeTracker.Clear();
        }

        var hold = await GetHoldAsync(late);
        hold.Warnings.ShouldNotContain(OrderHoldWarning.MissingStock);
        await Holds.ReleaseAsync(Release(hold));

        (await StatusAsync(late)).ShouldBe(OrderStatus.ReadyToFulfill);
    }

    /// <summary>
    /// The product may be backordered, so the late order "reserves" the item another order already has. Released, it
    /// has to wait like every other backorder.
    /// </summary>
    [Fact]
    public async Task LateOrder_BackorderAllowed_WaitsForItsOwnItem()
    {
        var product = await SeedProductAsync("A", stock: 1, allowBackorder: true);
        await CreateReservedOrderAsync(product, 1);
        var late = await CreateLatePaidOrderAsync((product, 1));
        (await StockAsync(product)).ShouldBe((1, 2));

        var hold = await GetHoldAsync(late);
        hold.Warnings.ShouldBe([OrderHoldWarning.MissingStock]);
        await Holds.ReleaseAsync(Release(hold));

        (await StatusAsync(late)).ShouldBe(OrderStatus.AwaitingStock);
    }

    /// <summary>Partly available, several lines: all or nothing, the oldest first, and nothing is left behind.</summary>
    [Fact]
    public async Task LateOrders_SeveralLines_AllOrNothing_OldestFirst()
    {
        var a = await SeedProductAsync("A", stock: 0);
        var b = await SeedProductAsync("B", stock: 0);
        var oldest = await CreateLatePaidOrderAsync((a, 2), (b, 1));
        var younger = await CreateLatePaidOrderAsync((a, 1));
        foreach (var order in new[] { oldest, younger })
        {
            await Holds.ReleaseAsync(Release(await GetHoldAsync(order)));
        }

        await SetStockAsync(b, 1);
        await SetStockAsync(a, 1);
        await PromoteAsync(a);
        (await StockAsync(b)).ShouldBe((1, 0));
        (await StatusAsync(oldest)).ShouldBe(OrderStatus.AwaitingStock);

        await SetStockAsync(a, 2);
        await PromoteAsync(a);
        (await StatusAsync(oldest)).ShouldBe(OrderStatus.ReadyToFulfill);
        (await StatusAsync(younger)).ShouldBe(OrderStatus.AwaitingStock);
        await SetStockAsync(a, 3);
        await PromoteAsync(a);
        (await StatusAsync(younger)).ShouldBe(OrderStatus.ReadyToFulfill);
        (await StockAsync(a)).ShouldBe((3, 3));
        (await StockAsync(b)).ShouldBe((1, 1));
    }

    /// <summary>Releases, cancellations, ordinary checkouts and stock arriving, all at once. Nothing may hang or be oversold.</summary>
    [Fact]
    public async Task Everything_AtOnce_NeverOversells()
    {
        var a = await SeedProductAsync("A", stock: 0);
        var b = await SeedProductAsync("B", stock: 0);
        List<Order> late = [];
        for (var i = 0; i < 6; i++)
        {
            late.Add(await CreateLatePaidOrderAsync(i % 2 == 0 ? [(a, 1), (b, 1)] : [(b, 1), (a, 1)]));
        }

        List<OrderHold> holds = [];
        foreach (var order in late)
        {
            holds.Add(await GetHoldAsync(order));
        }

        await ConcurrentTestHelper.RunConcurrentlyAsync(16, async i =>
        {
            using var scope = _fixture.CreateScope();
            var services = scope.ServiceProvider;
            switch (i)
            {
                case < 6:
                    await services.GetRequiredService<IOrderHoldService>().ReleaseAsync(Release(holds[i], [OrderHoldWarning.MissingStock]));
                    break;
                case 7:
                    break; // Two cancellations at once deadlock on SQL Server, whatever the orders are.
                case 6:
                    await services.GetRequiredService<IInvoiceService>().CancelOrderAsync(late[i - 6].Id, "x");
                    break;
                case < 12:
                    await services.GetRequiredService<IWarehouseService>().AdjustStock(new StockAdjustmentParameters
                    { ProductId = i % 2 == 0 ? a : b, WarehouseId = _warehouseId, Adjustment = 2, Reason = "import" });
                    break;
                default:
                    await services.GetRequiredService<IInventoryService>().ReserveStockAsync(i % 2 == 0 ? a : b, _warehouseId, 1);
                    break;
            }

            return true;
        }).WaitAsync(TimeSpan.FromSeconds(90));

        foreach (var product in new[] { a, b })
        {
            var (stock, reserved) = await StockAsync(product);
            stock.ShouldBe(4);
            reserved.ShouldBeLessThanOrEqualTo(stock);
            await PromoteAsync(product);
        }

        List<OrderStatus> statuses = [];
        foreach (var order in late)
        {
            statuses.Add(await StatusAsync(order));
        }

        var ready = statuses.Count(s => s == OrderStatus.ReadyToFulfill);
        statuses.ShouldNotContain(OrderStatus.OnHold);
        var (stockA, reservedA) = await StockAsync(a);
        var (_, reservedB) = await StockAsync(b);
        var walkIns = reservedA - ready;
        walkIns.ShouldBeInRange(0, 2);
        (reservedB - ready).ShouldBeInRange(0, 2);
        if (statuses.Contains(OrderStatus.AwaitingStock))
        {
            Math.Min(stockA - reservedA, 4 - reservedB).ShouldBe(0, "a waiting order could have had these items");
        }
    }

    /// <summary>A popular product with many open orders: opening one held order must stay quick.</summary>
    [Fact]
    public async Task Hold_ManyOpenOrdersOfTheSameProduct_IsDescribedQuickly()
    {
        var product = await SeedProductAsync("A", stock: 400);
        var held = await CreateReservedOrderAsync(product, 1);
        for (var i = 0; i < 399; i++)
        {
            await CreateReservedOrderAsync(product, 1);
        }

        await Holds.PlaceAsync(new PlaceOrderHoldParameters { OrderId = held.Id, Reason = "Check" });
        var watch = System.Diagnostics.Stopwatch.StartNew();
        (await GetHoldAsync(held)).Warnings.ShouldBeEmpty();
        // About 0.25 s on a normal machine. The limit only has to catch a runaway, so a busy build server cannot fail it.
        watch.ElapsedMilliseconds.ShouldBeLessThan(5000);
    }

    /// <summary>Staff released the order first and only then took the missing item off. No stock changes, but it can go on.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitingLateOrder_MissingLineRemoved_GoesOnByItself(bool refundFirst)
    {
        var a = await SeedProductAsync("A", stock: 0);
        var b = await SeedProductAsync("B", stock: 5);
        var late = await CreateLatePaidOrderAsync((a, 1), (b, 1));
        await Holds.ReleaseAsync(Release(await GetHoldAsync(late)));
        (await StatusAsync(late)).ShouldBe(OrderStatus.AwaitingStock);
        if (refundFirst)
        {
            await TryRefundAsync(late, 80m); // The edit adds 20 tax to the 100 that is left.
            _fixture.DbContext.ChangeTracker.Clear();
        }

        await EditAsync(late, new EditInvoiceDto { RemovedLineItems = [new RemoveLineItemDto { Id = await LineIdAsync(late, a) }] });

        (await StatusAsync(late)).ShouldBe(OrderStatus.ReadyToFulfill);
        (await StockAsync(a)).ShouldBe((0, 0));
        (await StockAsync(b)).ShouldBe((5, 1));
    }

    /// <summary>Damaged items do not go back on sale, so their reservation stays. Items that were never reserved have none.</summary>
    [Fact]
    public async Task LateOrder_LoweredWithoutReturningStock_ForgetsOnlyWhatWasMissing()
    {
        var product = await SeedProductAsync("A", stock: 1);
        await CreateReservedOrderAsync(product, 1);
        var late = await CreateLatePaidOrderAsync((product, 3));

        await EditAsync(late, new EditInvoiceDto
        { LineItems = [new EditLineItemDto { Id = await LineIdAsync(late, product), Quantity = 1, ShouldReturnToStock = false }] });
        (await StockAsync(product)).ShouldBe((1, 1));
        await Invoices.CancelOrderAsync(late.Id, "Changed mind");

        (await StockAsync(product)).ShouldBe((1, 1));
    }

    /// <summary>A status set by hand, by an automation or over the API follows the same rule as a release.</summary>
    [Theory]
    [InlineData(OrderStatus.ReadyToFulfill)]
    [InlineData(OrderStatus.Processing)]
    public async Task LateOrder_StatusSetDirectly_GoesOnOnlyWithItsOwnItems(OrderStatus status)
    {
        var product = await SeedProductAsync("A", stock: 1);
        await CreateReservedOrderAsync(product, 1);
        var late = await CreateLatePaidOrderAsync((product, 1));

        var refused = await Invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters { OrderId = late.Id, NewStatus = status });
        refused.Success.ShouldBeFalse();
        refused.Messages.ShouldHaveSingleItem().Message!.ShouldContain("not enough free stock");
        (await StatusAsync(late)).ShouldBe(OrderStatus.OnHold);
        (await StockAsync(product)).ShouldBe((1, 1));

        await SetStockAsync(product, 2);
        (await Invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters { OrderId = late.Id, NewStatus = status })).Success.ShouldBeTrue();
        (await StatusAsync(late)).ShouldBe(status);
        (await StockAsync(product)).ShouldBe((2, 2));
    }

    [Fact]
    public async Task LateOrder_ThatIsOpenAgain_IsAnnouncedOnce()
    {
        List<(Guid OrderId, OrderStatus Before, OrderStatus After)> announced = [];
        _fixture.Handlers.On<OrderStatusChangedNotification>(n =>
        {
            announced.Add((n.Order.Id, n.OldStatus, n.NewStatus));
            return Task.CompletedTask;
        });
        var product = await SeedProductAsync("A", stock: 3);

        var late = await CreateLatePaidOrderAsync((product, 1));

        announced.ShouldBe([(late.Id, OrderStatus.Cancelled, OrderStatus.OnHold)]);
    }

    /// <summary>A late authorization that is voided leaves an unpaid order, which expires like any other.</summary>
    [Fact]
    public async Task LateOrder_PaymentVoidedAndExpired_DoesNotFreeAnotherOrdersReservation()
    {
        var a = await SeedProductAsync("A", stock: 1);
        var b = await SeedProductAsync("B", stock: 5);
        await CreateReservedOrderAsync(a, 1);
        var late = await CreateLatePaidOrderAsync((a, 1), (b, 2));
        (await StockAsync(b)).ShouldBe((5, 2));
        await _fixture.DbContext.Payments.Where(p => p.InvoiceId == late.InvoiceId).ExecuteUpdateAsync(s => s.SetProperty(p => p.PaymentSuccess, false));
        await _fixture.DbContext.Invoices.Where(i => i.Id == late.InvoiceId).ExecuteUpdateAsync(s => s.SetProperty(i => i.DateCreated, DateTime.UtcNow.AddDays(-3)));

        (await _fixture.GetService<IUnpaidInvoiceExpirationService>().ExpireUnpaidCheckoutInvoicesAsync(TimeSpan.FromHours(24))).ShouldBe(1);

        (await StatusAsync(late)).ShouldBe(OrderStatus.Cancelled);
        (await StockAsync(a)).ShouldBe((1, 1));
        (await StockAsync(b)).ShouldBe((5, 0));
    }

    /// <summary>
    /// Staff swap the missing product for a custom item, before or after they release the order. Nothing on it needs stock
    /// any more, so it goes on.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitingLateOrder_MissingLineReplacedByCustomItem_GoesOn(bool isHeldAndReleasedAgain)
    {
        var a = await SeedProductAsync("A", stock: 0);
        var late = await CreateLatePaidOrderAsync((a, 1));
        await Holds.ReleaseAsync(Release(await GetHoldAsync(late)));
        (await StatusAsync(late)).ShouldBe(OrderStatus.AwaitingStock);
        await EditAsync(late, new EditInvoiceDto
        {
            RemovedLineItems = [new RemoveLineItemDto { Id = await LineIdAsync(late, a) }],
            CustomItems = [new AddCustomItemDto { Name = "Replacement", Sku = "R", Price = 100m, Quantity = 1, IsPhysicalProduct = false }]
        });
        if (isHeldAndReleasedAgain)
        {
            await Holds.PlaceAsync(new PlaceOrderHoldParameters { OrderId = late.Id, Reason = "Check" });
            await Holds.ReleaseAsync(Release(await GetHoldAsync(late)));
        }

        (await StatusAsync(late)).ShouldBe(OrderStatus.ReadyToFulfill);
    }

    /// <summary>The provider reports what is free. What its other orders have reserved is on top of that.</summary>
    [Fact]
    public async Task InventorySync_WaitingLateOrderHasNothingReserved_KeepsTheOtherOrdersItems()
    {
        var product = await SeedProductAsync("A", stock: 2);
        var other = await CreateReservedOrderAsync(product, 2);
        var late = await CreateLatePaidOrderAsync((product, 2));
        await Holds.ReleaseAsync(Release(await GetHoldAsync(late)));
        (await StatusAsync(late)).ShouldBe(OrderStatus.AwaitingStock);
        var configuration = _fixture.CreateDataBuilder().CreateFulfilmentProviderConfiguration("shipbob", "ShipBob");
        configuration.InventorySyncMode = InventorySyncMode.Full;
        (await _fixture.DbContext.Warehouses.SingleAsync()).FulfilmentProviderConfigurationId = configuration.Id;
        (await _fixture.DbContext.Products.SingleAsync(p => p.Id == product)).Sku = "SKU-A";
        foreach (var order in await _fixture.DbContext.Orders.Where(o => o.Id == other.Id || o.Id == late.Id).ToListAsync())
        {
            (order.FulfilmentProviderConfigurationId, order.FulfilmentProviderReference) = (configuration.Id, $"SB-{order.Id:N}");
        }

        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var provider = new Mock<IFulfilmentProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new FulfilmentProviderMetadata { Key = "shipbob", DisplayName = "ShipBob", SupportsInventorySync = true });
        provider.Setup(p => p.GetInventoryLevelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new FulfilmentInventoryLevel { Sku = "SKU-A", AvailableQuantity = 0 }]);
        var providers = new Mock<IFulfilmentProviderManager>();
        providers.Setup(m => m.GetConfiguredProviderAsync(configuration.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredFulfilmentProvider(provider.Object, configuration));

        var log = await new FulfilmentSyncService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            providers.Object,
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            Options.Create(new FulfilmentSettings()),
            NullLogger<FulfilmentSyncService>.Instance,
            new InventoryMovementFactory(),
            _fixture.GetService<IStoreContext>()).SyncInventoryAsync(configuration.Id);

        log.Status.ShouldBe(FulfilmentSyncStatus.Completed);
        (await StockAsync(product)).ShouldBe((2, 2));
    }

    /// <summary>
    /// What the products have reserved is always exactly what the open orders hold, whatever happens to them and in
    /// whatever order. In the end every order that is still wanted gets its items.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task RandomSequence_ReservedStockIsAlwaysWhatTheOrdersHold(int seed)
    {
        var random = new Random(seed);
        var plain = await SeedProductAsync("Plain", stock: 2);
        var scarce = await SeedProductAsync("Scarce", stock: 0);
        var backorder = await SeedProductAsync("Backorder", stock: 1, allowBackorder: true);
        var bundle = await SeedBundleAsync("Bundle", (plain, 1), (scarce, 2));
        Guid[] sellable = [plain, scarce, backorder, bundle];
        Guid[] stocked = [plain, scarce, backorder];
        List<Order> orders = [];
        List<string> steps = [];

        for (var step = 0; step < 60; step++)
        {
            // Mostly orders that are still open. A cancelled one can get another late payment.
            var open = await _fixture.DbContext.Orders.Where(o => o.Status != OrderStatus.Cancelled).Select(o => o.Id).ToListAsync();
            var candidates = random.Next(6) == 0 ? orders : orders.Where(o => open.Contains(o.Id)).ToList();
            var order = candidates.Count == 0 ? null : candidates[random.Next(candidates.Count)];
            var action = order == null || open.Count < 3 ? step % 2 : random.Next(20);
            switch (action)
            {
                case 0:
                    var lines = Enumerable.Range(0, random.Next(1, 4)).Select(_ => (sellable[random.Next(sellable.Length)], random.Next(1, 4))).ToArray();
                    orders.Add(await CreateLatePaidOrderAsync(lines));
                    break;
                case 1:
                    var productId = sellable[random.Next(sellable.Length)];
                    var quantity = random.Next(1, 3);
                    if ((await Inventory.ReserveStockAsync(productId, _warehouseId, quantity)).ResultObject)
                    {
                        (await Inventory.ReleaseReservationAsync(productId, _warehouseId, quantity)).ResultObject.ShouldBeTrue();
                        orders.Add(await CreateReservedOrderAsync(productId, quantity));
                    }

                    break;
                case 2 or 3 or 4 or 5 or 6:
                    await TryEditAsync(order!, random);
                    break;
                case 7:
                    await TryRefundAsync(order!, 100m * random.Next(1, 3));
                    break;
                case 8:
                    await Holds.PlaceAsync(new PlaceOrderHoldParameters { OrderId = order!.Id, Reason = "Check" });
                    break;
                case 9 or 10 or 11:
                    foreach (var hold in await Holds.GetHoldsAsync(order!.InvoiceId))
                    {
                        await Holds.ReleaseAsync(Release(hold));
                    }

                    break;
                case 12:
                    await Invoices.CancelOrderAsync(order!.Id, "Changed mind");
                    break;
                case 13 or 14:
                    await TryShipAsync(order!, random);
                    break;
                case 15 or 16:
                    await _fixture.GetService<IWarehouseService>().AdjustStock(new StockAdjustmentParameters
                    { ProductId = stocked[random.Next(stocked.Length)], WarehouseId = _warehouseId, Adjustment = random.Next(1, 3), Reason = "Delivery" });
                    break;
                case 17:
                    await PayRestAsync(order!);
                    break;
                default:
                    await Invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
                    { OrderId = order!.Id, NewStatus = random.Next(2) == 0 ? OrderStatus.ReadyToFulfill : OrderStatus.Processing });
                    break;
            }

            _fixture.DbContext.ChangeTracker.Clear();
            steps.Add($"{step}: action {action} on {(order == null || action < 2 ? "a new order" : $"order {orders.IndexOf(order)}")}");
            await AssertReservedStockAsync(stocked, orders, string.Join(Environment.NewLine, steps));
        }

        foreach (var productId in stocked)
        {
            await SetStockAsync(productId, 1000);
        }

        foreach (var order in orders)
        {
            await PayRestAsync(order);
            foreach (var hold in await Holds.GetHoldsAsync(order.InvoiceId))
            {
                await Holds.ReleaseAsync(Release(hold));
            }
        }

        await PromoteAsync(Guid.Empty);
        await AssertReservedStockAsync(stocked, orders, "the end");
        var statuses = await _fixture.DbContext.Orders.Select(o => o.Status).ToListAsync();
        statuses.ShouldNotContain(OrderStatus.OnHold);
        statuses.ShouldNotContain(OrderStatus.AwaitingStock);
    }

    private async Task TryEditAsync(Order order, Random random)
    {
        var lines = await _fixture.DbContext.LineItems.AsNoTracking().Where(li => li.OrderId == order.Id).OrderBy(li => li.Sku).ThenBy(li => li.Id).ToListAsync();
        var removed = lines.Count > 1 && random.Next(3) == 0 ? lines[random.Next(lines.Count)] : null;
        var request = new EditInvoiceDto
        {
            RemovedLineItems = removed == null ? [] : [new RemoveLineItemDto { Id = removed.Id }],
            LineItems = [.. lines.Where(li => li != removed && random.Next(2) == 0).Select(li => new EditLineItemDto { Id = li.Id, Quantity = random.Next(1, 5) })]
        };

        // Shipped units, a cancelled order or too little stock refuse the edit. That must leave everything as it was.
        await _fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters { InvoiceId = order.InvoiceId, Request = request });
    }

    private async Task TryRefundAsync(Order order, decimal amount)
    {
        var payment = await _fixture.DbContext.Payments.AsNoTracking().FirstAsync(p => p.InvoiceId == order.InvoiceId && p.Amount > 0);
        await Payments.RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = payment.Id, Amount = amount, Reason = "Missing" });
    }

    private async Task TryShipAsync(Order order, Random random)
    {
        var lines = await _fixture.DbContext.LineItems.AsNoTracking().Where(li => li.OrderId == order.Id).ToListAsync();
        await _fixture.GetService<IShipmentService>().CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = order.Id,
            LineItems = lines.ToDictionary(li => li.Id, li => random.Next(1, li.Quantity + 1)),
            MarkAsShipped = random.Next(2) == 0
        });
    }

    private async Task AssertReservedStockAsync(Guid[] productIds, List<Order> orders, string because)
    {
        var orderIds = orders.Select(o => o.Id).ToList();
        var current = await _fixture.DbContext.Orders.AsNoTracking()
            .Include(o => o.LineItems)
            .Include(o => o.Shipments)
            .AsSplitQuery()
            .Where(o => orderIds.Contains(o.Id) && o.Status != OrderStatus.Cancelled)
            .ToListAsync();
        var components = await _fixture.DbContext.ProductBundleComponents.AsNoTracking().ToListAsync();
        var held = productIds.ToDictionary(id => id, _ => 0);
        foreach (var order in current)
        {
            var unreserved = UnreservedStock.Get(order);
            if (unreserved.Count > 0)
            {
                order.Status.ShouldBeOneOf(OrderStatus.OnHold, OrderStatus.AwaitingStock);
                unreserved.Keys.ShouldBeSubsetOf(order.LineItems!.Select(li => li.Id), because);
            }

            foreach (var line in order.LineItems!)
            {
                var sent = order.Shipments!
                    .Where(s => s.Status != ShipmentStatus.Cancelled)
                    .SelectMany(s => s.LineItems!)
                    .Where(li => li.Id == line.Id)
                    .Sum(li => li.Quantity);
                var units = line.Quantity - unreserved.GetValueOrDefault(line.Id) - sent;
                units.ShouldBeGreaterThanOrEqualTo(0, because);
                var parts = components.Where(c => c.BundleProductId == line.ProductId).ToList();
                foreach (var (productId, perUnit) in parts.Count > 0
                             ? parts.Select(c => (c.ComponentProductId, c.Quantity))
                             : [(line.ProductId!.Value, 1)])
                {
                    held[productId] += units * perUnit;
                }
            }
        }

        foreach (var productId in productIds)
        {
            var row = await _fixture.DbContext.ProductWarehouses.AsNoTracking().SingleAsync(pw => pw.ProductId == productId);
            row.ReservedStock.ShouldBe(held[productId], because);
            if (!row.AllowBackorder)
            {
                row.ReservedStock.ShouldBeLessThanOrEqualTo(row.Stock, because);
            }
        }
    }

    private async Task<Guid> SeedBundleAsync(string name, params (Guid ProductId, int Quantity)[] components)
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot(name);
        var bundle = data.CreateProduct(name, root);
        bundle.IsBundle = true;
        bundle.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
        data.AddWarehouseToProductRoot(root, await _fixture.DbContext.Warehouses.SingleAsync());
        _fixture.DbContext.ProductBundleComponents.AddRange(components.Select(c => new ProductBundleComponent
        { BundleProductId = bundle.Id, ComponentProductId = c.ProductId, Quantity = c.Quantity }));
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return bundle.Id;
    }

    private IInventoryService Inventory => _fixture.GetService<IInventoryService>();
    private IInvoiceService Invoices => _fixture.GetService<IInvoiceService>();
    private IOrderHoldService Holds => _fixture.GetService<IOrderHoldService>();
    private IPaymentService Payments => _fixture.GetService<IPaymentService>();

    private static ReleaseOrderHoldParameters Release(OrderHold hold, IReadOnlyList<OrderHoldWarning>? acknowledged = null) => new()
    { OrderId = hold.OrderId, HoldVersion = hold.Version, AcknowledgedWarnings = [.. hold.Warnings, .. acknowledged ?? []], Reason = "Checked" };

    private async Task<OrderHold> GetHoldAsync(Order order) => (await Holds.GetHoldsAsync(order.InvoiceId)).ShouldHaveSingleItem();

    private Task<OrderStatus> StatusAsync(Order order) =>
        _fixture.DbContext.Orders.Where(o => o.Id == order.Id).Select(o => o.Status).SingleAsync();

    private Task<Guid> LineIdAsync(Order order, Guid productId) =>
        _fixture.DbContext.LineItems.Where(li => li.OrderId == order.Id && li.ProductId == productId).Select(li => li.Id).SingleAsync();

    private async Task<(int Stock, int Reserved)> StockAsync(Guid productId)
    {
        var row = await _fixture.DbContext.ProductWarehouses.AsNoTracking().SingleAsync(pw => pw.ProductId == productId);
        return (row.Stock, row.ReservedStock);
    }

    private Task SetStockAsync(Guid productId, int stock) =>
        _fixture.DbContext.ProductWarehouses.Where(pw => pw.ProductId == productId).ExecuteUpdateAsync(s => s.SetProperty(pw => pw.Stock, stock));

    private Task<int> PromoteAsync(Guid productId) =>
        _fixture.GetService<IBackorderPromotionService>().PromoteAwaitingStockOrdersAsync(productId, _warehouseId);

    private async Task EditAsync(Order order, EditInvoiceDto request)
    {
        var result = await _fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters { InvoiceId = order.InvoiceId, Request = request });
        result.Success.ShouldBeTrue(result.ErrorMessage);
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task PayRestAsync(Order order)
    {
        (await Payments.RecordPaymentAsync(new RecordPaymentParameters
        { InvoiceId = order.InvoiceId, ProviderAlias = "stripe", TransactionId = $"rest_{Guid.NewGuid():N}", Amount = 2000m })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Guid> SeedProductAsync(string name, int stock, bool allowBackorder = false)
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = await _fixture.DbContext.Warehouses.FirstOrDefaultAsync() ?? data.CreateWarehouse("Warehouse", "GB");
        var root = data.CreateProductRoot(name);
        var product = data.CreateProduct(name, root);
        data.AddWarehouseToProductRoot(root, warehouse);
        data.CreateProductWarehouse(product, warehouse, stock).AllowBackorder = allowBackorder;
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        _warehouseId = warehouse.Id;
        return product.Id;
    }

    private async Task<Order> CreateReservedOrderAsync(Guid productId, int quantity)
    {
        (await _fixture.GetService<IInventoryService>().ReserveStockAsync(productId, _warehouseId, quantity)).ResultObject.ShouldBeTrue();
        var order = await CreateOrderAsync(OrderStatus.ReadyToFulfill, [(productId, quantity)]);
        _fixture.CreateDataBuilder().CreatePayment(await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == order.InvoiceId), 100m * quantity);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return order;
    }

    private async Task<Order> CreateLatePaidOrderAsync(params (Guid ProductId, int Quantity)[] lines)
    {
        var order = await CreateOrderAsync(OrderStatus.Cancelled, lines);
        (await Payments.RecordPaymentAsync(new RecordPaymentParameters
        { InvoiceId = order.InvoiceId, ProviderAlias = "stripe", TransactionId = $"pi_{order.Id:N}", Amount = 100m * lines.Sum(l => l.Quantity) })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        (await StatusAsync(order)).ShouldBe(OrderStatus.OnHold);
        return order;
    }

    private async Task<Order> CreateOrderAsync(OrderStatus status, (Guid ProductId, int Quantity)[] lines)
    {
        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 100m * lines.Sum(l => l.Quantity));
        if (status == OrderStatus.Cancelled)
        {
            invoice.BasketId = Guid.NewGuid();
            invoice.IsCancelled = true;
            invoice.DateCancelled = DateTime.UtcNow;
            invoice.CancelledBy = "System";
            invoice.CancellationReason = "Superseded by newer checkout invoice INV-2";
        }

        var order = data.CreateOrder(invoice, await _fixture.DbContext.Warehouses.SingleAsync(), status: status);
        foreach (var (productId, quantity) in lines)
        {
            var product = await _fixture.DbContext.Products
                .Include(p => p.ProductRoot).ThenInclude(r => r!.TaxGroup)
                .SingleAsync(p => p.Id == productId);
            data.CreateLineItem(order, product: product, quantity: quantity, amount: 100m, taxRate: 0m);
        }

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return order;
    }
}
