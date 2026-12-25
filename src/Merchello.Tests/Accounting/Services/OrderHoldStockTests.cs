using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// An order that waits for stock only goes on with items that are reserved for it. Items of other orders are never used,
/// whatever those orders are doing.
/// </summary>
[Collection("Integration Tests")]
public class OrderHoldStockTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IOrderHoldService _holds;
    private readonly IInventoryService _inventory;
    private Guid _productId;
    private Guid _warehouseId;

    public OrderHoldStockTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _holds = fixture.GetService<IOrderHoldService>();
        _inventory = fixture.GetService<IInventoryService>();
    }

    [Theory]
    [InlineData(OrderStatus.ReadyToFulfill)]
    [InlineData(OrderStatus.Processing)]
    [InlineData(OrderStatus.PartiallyShipped)]
    [InlineData(OrderStatus.OnHold)]
    [InlineData(OrderStatus.FulfilmentFailed)]
    public async Task Release_LatePaidOrder_DoesNotTakeAnItemReservedForAnotherOrder(OrderStatus otherStatus)
    {
        await SeedProductAsync(stock: 1);
        var other = await CreateReservedOrderAsync(otherStatus);
        var late = await CreateLatePaidOrderAsync();
        var hold = await GetHoldAsync(late);
        hold.Warnings.ShouldBe([OrderHoldWarning.MissingStock]);
        hold.ReleaseStatus.ShouldBe(OrderStatus.AwaitingStock);

        (await _holds.ReleaseAsync(Release(hold))).ResultObject.ShouldBe(OrderStatus.AwaitingStock);

        await AssertStockAsync(stock: 1, reserved: 1);
        (await GetStatusAsync(other)).ShouldBe(otherStatus);

        // Its own item arrives.
        await SetStockAsync(2);
        await PromoteAsync();
        (await GetStatusAsync(late)).ShouldBe(OrderStatus.ReadyToFulfill);
        await AssertStockAsync(stock: 2, reserved: 2);
    }

    [Fact]
    public async Task WaitingOrder_GetsItsOwnReservation_AndGivesItBackWhenItIsCancelled()
    {
        await SeedProductAsync(stock: 0);
        var late = await CreateLatePaidOrderAsync();
        await SetStockAsync(1);
        var hold = await GetHoldAsync(late);
        hold.Warnings.ShouldBeEmpty();

        (await _holds.ReleaseAsync(Release(hold))).ResultObject.ShouldBe(OrderStatus.ReadyToFulfill);

        await AssertStockAsync(stock: 1, reserved: 1);
        (await _fixture.DbContext.InventoryMovements.AsNoTracking().SingleAsync(m => m.ReferenceId == late.Id)).ReservedDelta.ShouldBe(1);
        (await _inventory.ReserveStockAsync(_productId, _warehouseId, 1)).ResultObject.ShouldBeFalse();
        (await _fixture.GetService<IInvoiceService>().CancelOrderAsync(late.Id, "Changed my mind")).ResultObject.ShouldBeTrue();
        await AssertStockAsync(stock: 1, reserved: 0);
    }

    /// <summary>An order without a reservation is older, but only the younger one has a claim to the item.</summary>
    [Fact]
    public async Task Backorder_IsPromotedAsBefore_AlsoBehindAnOrderWithoutAReservation()
    {
        await SeedProductAsync(stock: 0);
        var late = await CreateLatePaidOrderAsync();
        (await _holds.ReleaseAsync(Release(await GetHoldAsync(late)))).ResultObject.ShouldBe(OrderStatus.AwaitingStock);
        await _fixture.DbContext.ProductWarehouses.ExecuteUpdateAsync(s => s.SetProperty(pw => pw.AllowBackorder, true));
        var backorder = await CreateReservedOrderAsync(OrderStatus.AwaitingStock);

        await SetStockAsync(1);
        (await PromoteAsync()).ShouldBe(1);

        (await GetStatusAsync(backorder)).ShouldBe(OrderStatus.ReadyToFulfill);
        (await GetStatusAsync(late)).ShouldBe(OrderStatus.AwaitingStock);
        await AssertStockAsync(stock: 1, reserved: 1);
    }

    /// <summary>Staff pay back a part, for example for the delay. The customer still gets the item when it arrives.</summary>
    [Theory]
    [InlineData(30, OrderStatus.ReadyToFulfill)]
    [InlineData(100, OrderStatus.AwaitingStock)]
    public async Task PaidBackorder_IsPromotedAfterAPartialRefund(int refund, OrderStatus expected)
    {
        await SeedProductAsync(stock: 0, allowBackorder: true);
        var backorder = await CreateReservedOrderAsync(OrderStatus.AwaitingStock);
        var paymentId = await _fixture.DbContext.Payments.Where(p => p.InvoiceId == backorder.InvoiceId).Select(p => p.Id).SingleAsync();
        (await _fixture.GetService<IPaymentService>().RecordManualRefundAsync(new RecordManualRefundParameters
        {
            PaymentId = paymentId,
            Amount = refund,
            Reason = "Sorry for the delay"
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        await SetStockAsync(1);
        await PromoteAsync();

        (await GetStatusAsync(backorder)).ShouldBe(expected);
    }

    [Fact]
    public async Task TwoReleasesAtOnce_OneFreeItem_OnlyOneOrderGetsIt()
    {
        await SeedProductAsync(stock: 0);
        var orders = new[] { await CreateLatePaidOrderAsync(), await CreateLatePaidOrderAsync() };
        await SetStockAsync(1);
        var holds = new[] { await GetHoldAsync(orders[0]), await GetHoldAsync(orders[1]) };

        await ConcurrentTestHelper.RunConcurrentlyAsync(2, async i =>
        {
            using var scope = _fixture.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IOrderHoldService>().ReleaseAsync(
                Release(holds[i], [OrderHoldWarning.MissingStock]));
        });

        OrderStatus[] statuses = [await GetStatusAsync(orders[0]), await GetStatusAsync(orders[1])];
        statuses.ShouldBe([OrderStatus.ReadyToFulfill, OrderStatus.AwaitingStock], ignoreOrder: true);
        await AssertStockAsync(stock: 1, reserved: 1);
    }

    [Fact]
    public async Task WaitingBundle_ReservesItsComponents()
    {
        await SeedProductAsync(stock: 0);
        var data = _fixture.CreateDataBuilder();
        var bundle = data.CreateProduct("Bundle", data.CreateProductRoot("Bundle"));
        bundle.IsBundle = true;
        bundle.BundleFulfilmentMode = BundleFulfilmentMode.ExplodeComponents;
        _fixture.DbContext.ProductBundleComponents.Add(new ProductBundleComponent
        { BundleProductId = bundle.Id, ComponentProductId = _productId, Quantity = 2 });
        await data.SaveChangesAsync();
        var late = await CreateLatePaidOrderAsync(bundle.Id);

        await SetStockAsync(1);
        (await _holds.ReleaseAsync(Release(await GetHoldAsync(late)))).ResultObject.ShouldBe(OrderStatus.AwaitingStock);
        await AssertStockAsync(stock: 1, reserved: 0);

        await SetStockAsync(2);
        await PromoteAsync();
        (await GetStatusAsync(late)).ShouldBe(OrderStatus.ReadyToFulfill);
        await AssertStockAsync(stock: 2, reserved: 2);
    }

    /// <summary>
    /// The renewal is held without a reservation and without a mark that says so.
    /// </summary>
    [Fact]
    public async Task Hold_RenewalFoundTheLastItemReservedForSomebodyElse_WarnsAboutStock()
    {
        await SeedProductAsync(stock: 1);
        await CreateReservedOrderAsync(OrderStatus.ReadyToFulfill);
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer("renewal@example.com");
        await data.SaveChangesAsync();
        var subscriptions = _fixture.GetService<ISubscriptionService>();
        var subscription = (await subscriptions.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = _productId,
            PaymentProviderAlias = "manual",
            PlanName = "Plan",
            UnitAmount = 30m,
            CurrencyCode = "GBP",
            Quantity = 1,
            WarehouseId = _warehouseId
        })).ResultObject!;
        (await subscriptions.ProcessRenewalWebhookAsync("manual", new SubscriptionWebhookData
        {
            ProviderSubscriptionId = subscription.ProviderSubscriptionId,
            ProviderInvoiceId = "inv_1",
            Amount = 30m,
            CurrencyCode = "GBP",
            Quantity = 1
        }, transactionId: "tx_1")).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        var renewal = await _fixture.DbContext.Orders.AsNoTracking().SingleAsync(o => o.Status == OrderStatus.OnHold);

        (await GetHoldAsync(renewal)).Warnings.ShouldBe([OrderHoldWarning.MissingStock]);
    }

    [Theory]
    [InlineData(OrderStatus.ReadyToFulfill, 2)]
    [InlineData(OrderStatus.AwaitingStock, 1)] // waits behind the held order
    public async Task Hold_TheOrderHasItsOwnReservation_DoesNotWarn(OrderStatus otherStatus, int stock)
    {
        await SeedProductAsync(stock, allowBackorder: true);
        var held = await CreateReservedOrderAsync(OrderStatus.ReadyToFulfill);
        await CreateReservedOrderAsync(otherStatus);
        (await _holds.PlaceAsync(new PlaceOrderHoldParameters { OrderId = held.Id, Reason = "Check" })).ResultObject.ShouldBe(OrderStatus.OnHold);

        (await GetHoldAsync(held)).Warnings.ShouldBeEmpty();
    }

    private static ReleaseOrderHoldParameters Release(OrderHold hold, IReadOnlyList<OrderHoldWarning>? acknowledged = null) => new()
    { OrderId = hold.OrderId, HoldVersion = hold.Version, AcknowledgedWarnings = acknowledged ?? hold.Warnings, Reason = "Checked" };

    private async Task<OrderHold> GetHoldAsync(Order order) => (await _holds.GetHoldsAsync(order.InvoiceId)).ShouldHaveSingleItem();

    private Task<OrderStatus> GetStatusAsync(Order order) =>
        _fixture.DbContext.Orders.Where(o => o.Id == order.Id).Select(o => o.Status).SingleAsync();

    private Task<int> PromoteAsync() =>
        _fixture.GetService<IBackorderPromotionService>().PromoteAwaitingStockOrdersAsync(_productId, _warehouseId);

    private Task SetStockAsync(int stock) =>
        _fixture.DbContext.ProductWarehouses.ExecuteUpdateAsync(s => s.SetProperty(pw => pw.Stock, stock));

    private async Task AssertStockAsync(int stock, int reserved)
    {
        var row = await _fixture.DbContext.ProductWarehouses.AsNoTracking().SingleAsync();
        (row.Stock, row.ReservedStock).ShouldBe((stock, reserved));
    }

    private async Task SeedProductAsync(int stock, bool allowBackorder = false)
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Warehouse", "GB");
        var root = data.CreateProductRoot("Item");
        root.IsSubscriptionProduct = true;
        var product = data.CreateProduct("Item", root);
        data.AddWarehouseToProductRoot(root, warehouse);
        data.CreateProductWarehouse(product, warehouse, stock).AllowBackorder = allowBackorder;
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        (_productId, _warehouseId) = (product.Id, warehouse.Id);
    }

    private async Task<Order> CreateReservedOrderAsync(OrderStatus status)
    {
        (await _inventory.ReserveStockAsync(_productId, _warehouseId, 1)).ResultObject.ShouldBeTrue();
        var order = await CreateOrderAsync(status, _productId);
        _fixture.CreateDataBuilder().CreatePayment(await _fixture.DbContext.Invoices.SingleAsync(i => i.Id == order.InvoiceId), 100m);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return order;
    }

    /// <summary>A payment that arrives after the checkout was replaced reopens the order, which finds no stock.</summary>
    private async Task<Order> CreateLatePaidOrderAsync(Guid? productId = null)
    {
        var order = await CreateOrderAsync(OrderStatus.Cancelled, productId ?? _productId);
        (await _fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        { InvoiceId = order.InvoiceId, ProviderAlias = "stripe", TransactionId = $"pi_{order.Id:N}", Amount = 100m })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        (await GetStatusAsync(order)).ShouldBe(OrderStatus.OnHold);
        return order;
    }

    private async Task<Order> CreateOrderAsync(OrderStatus status, Guid productId)
    {
        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 100m);
        if (status == OrderStatus.Cancelled)
        {
            invoice.BasketId = Guid.NewGuid();
            invoice.IsCancelled = true;
            invoice.DateCancelled = DateTime.UtcNow;
            invoice.CancelledBy = "System";
            invoice.CancellationReason = "Superseded by newer checkout invoice INV-2";
        }

        var order = data.CreateOrder(invoice, await _fixture.DbContext.Warehouses.SingleAsync(), status: status);
        var product = await _fixture.DbContext.Products
            .Include(p => p.ProductRoot).ThenInclude(r => r!.TaxGroup)
            .SingleAsync(p => p.Id == productId);
        data.CreateLineItem(order, product: product, quantity: 1, amount: 100m, taxRate: 0m);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return order;
    }
}
