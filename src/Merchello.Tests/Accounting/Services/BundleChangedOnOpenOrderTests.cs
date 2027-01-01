using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// Staff change what is in a set while it is on open orders. Those orders keep the parts they reserved: these are sent, given
/// back and restocked, and nothing happens to the stock of a part that was never sold.
/// </summary>
[Collection("Integration Tests")]
public class BundleChangedOnOpenOrderTests : IClassFixture<ServiceTestFixture>
{
    private const string Ordered = "MUG 10/4, PLATE 10/3, BOWL 10/3";
    private const string NothingOrdered = "MUG 10/0, PLATE 10/1, BOWL 10/3";
    private const string Sent = "MUG 6/0, PLATE 8/1, BOWL 10/3";

    private readonly ServiceTestFixture _fixture;

    public BundleChangedOnOpenOrderTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [MemberData(nameof(BundleShop.Changes), MemberType = typeof(BundleShop))]
    public async Task OrderIsCancelled_ItsPartsAreFreeAgain(string change)
    {
        var (shop, order) = await OrderAndChangeAsync(change);

        await Invoices.CancelOrderAsync(order.Id, "test");

        (await shop.GetStockAsync()).ShouldBe(NothingOrdered);
    }

    [Theory]
    [MemberData(nameof(BundleShop.Changes), MemberType = typeof(BundleShop))]
    public async Task OrderIsCalledShipped_ItsPartsLeaveStock(string change)
    {
        var (shop, order) = await OrderAndChangeAsync(change);

        await SetStatusAsync(order, OrderStatus.Processing);
        await SetStatusAsync(order, OrderStatus.Shipped);

        (await shop.GetStockAsync()).ShouldBe(Sent);
    }

    [Theory]
    [MemberData(nameof(BundleShop.Changes), MemberType = typeof(BundleShop))]
    public async Task OneSetIsSent_AndComesBack(string change)
    {
        var (shop, order) = await OrderAndChangeAsync(change);
        var shipments = _fixture.GetService<IShipmentService>();

        var created = await shipments.CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = order.Id,
            LineItems = new Dictionary<Guid, int> { [await shop.GetLineIdAsync(order.Id)] = 1 }
        });

        created.Success.ShouldBeTrue(created.Messages.FirstOrDefault()?.Message);
        (await shop.GetStockAsync()).ShouldBe("MUG 8/2, PLATE 9/2, BOWL 10/3");
        (await shipments.DeleteShipmentAsync(created.ResultObject!.Id)).ShouldBeTrue();
        (await shop.GetStockAsync()).ShouldBe(Ordered);
    }

    [Theory]
    [MemberData(nameof(BundleShop.Changes), MemberType = typeof(BundleShop))]
    public async Task ParcelsAreMadeForTheWholeOrder_AndTheOrderIsCancelled(string change)
    {
        var (shop, order) = await OrderAndChangeAsync(change);

        (await _fixture.GetService<IShipmentService>().CreateShipmentsFromOrderAsync(new CreateShipmentsParameters { OrderId = order.Id })).ShouldHaveSingleItem();

        (await shop.GetStockAsync()).ShouldBe(Sent);
        await Invoices.CancelOrderAsync(order.Id, "test");
        (await shop.GetStockAsync()).ShouldBe(NothingOrdered);
    }

    [Theory]
    [MemberData(nameof(BundleShop.Changes), MemberType = typeof(BundleShop))]
    public async Task QuantityIsChanged_ForThePartsOfTheOrder(string change)
    {
        var (shop, order) = await OrderAndChangeAsync(change);
        var lineId = await shop.GetLineIdAsync(order.Id);

        await EditAsync(order, new EditInvoiceDto { LineItems = [new EditLineItemDto { Id = lineId, Quantity = 3 }] });
        (await shop.GetStockAsync()).ShouldBe("MUG 10/6, PLATE 10/4, BOWL 10/3");

        await EditAsync(order, new EditInvoiceDto { LineItems = [new EditLineItemDto { Id = lineId, Quantity = 1 }] });
        (await shop.GetStockAsync()).ShouldBe("MUG 10/2, PLATE 10/2, BOWL 10/3");

        await Invoices.CancelOrderAsync(order.Id, "test");
        (await shop.GetStockAsync()).ShouldBe(NothingOrdered);
    }

    [Fact]
    public async Task LineIsReplaced_ByTheSameSet_AndTheOrderIsCancelled()
    {
        var (shop, order) = await OrderAndChangeAsync("other part");

        await EditAsync(order, new EditInvoiceDto
        {
            RemovedLineItems = [new RemoveLineItemDto { Id = await shop.GetLineIdAsync(order.Id) }],
            ProductsToAdd = [new AddProductToOrderDto { ProductId = shop.Set.Id, Quantity = 1, WarehouseId = shop.WarehouseId, ShippingOptionId = shop.ShippingOptionId }]
        });

        await Invoices.CancelOrderAsync(order.Id, "test");
        (await shop.GetStockAsync()).ShouldBe(NothingOrdered);
    }

    /// <summary>The set is added to an order by staff, and changed after that.</summary>
    [Fact]
    public async Task SetAddedByStaff_IsRememberedToo()
    {
        var shop = await new BundleShop(_fixture).OpenAsync();
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice("staff@example.com", total: 10m);
        var order = builder.CreateOrder(invoice, await _fixture.DbContext.Warehouses.SingleAsync(), status: OrderStatus.ReadyToFulfill);
        builder.CreateLineItem(order, name: "Card", amount: 10m, isTaxable: false, taxRate: 0m).LineItemType = LineItemType.Custom;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        await EditAsync(order, new EditInvoiceDto
        {
            ProductsToAdd = [new AddProductToOrderDto { ProductId = shop.Set.Id, Quantity = 2, WarehouseId = shop.WarehouseId, ShippingOptionId = shop.ShippingOptionId }]
        });
        (await shop.GetStockAsync()).ShouldBe(Ordered);

        await shop.ChangeSetAsync("other part");
        await Invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = order.InvoiceId, Reason = "test" });

        (await shop.GetStockAsync()).ShouldBe(NothingOrdered);
    }

    [Theory]
    [MemberData(nameof(BundleShop.Changes), MemberType = typeof(BundleShop))]
    public async Task LatePayment_ReservesThePartsOfTheOrderAgain(string change)
    {
        var shop = await new BundleShop(_fixture).OpenAsync();
        var order = await shop.OrderAsync(units: 2);
        await Invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = order.InvoiceId, Reason = "test" });
        await shop.ChangeSetAsync(change);
        await _fixture.DbContext.Invoices.ExecuteUpdateAsync(set => set
            .SetProperty(i => i.CancelledBy, "System")
            .SetProperty(i => i.CancellationReason, "Superseded by newer checkout invoice INV-2"));
        _fixture.DbContext.ChangeTracker.Clear();

        await PayAsync(order);

        (await _fixture.DbContext.Orders.AsNoTracking().SingleAsync()).Status.ShouldBe(OrderStatus.OnHold);
        (await shop.GetStockAsync()).ShouldBe(Ordered);
    }

    [Theory]
    [MemberData(nameof(BundleShop.Changes), MemberType = typeof(BundleShop))]
    public async Task ReturnedSet_GoesBackAsItsParts(string change)
    {
        var (shop, order) = await OrderAndChangeAsync(change);
        await PayAsync(order);
        await SetStatusAsync(order, OrderStatus.Processing);
        await SetStatusAsync(order, OrderStatus.Shipped);
        var returns = _fixture.GetService<IReturnService>();
        var reason = (await returns.CreateReturnReasonAsync(new CreateReturnReasonParameters { Name = "Changed my mind", IsActive = true })).ResultObject!;
        var created = await returns.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = order.InvoiceId,
            ReturnType = ReturnType.Refund,
            AutoApprove = true,
            LineItems = [new CreateReturnLineItemParameters { OriginalLineItemId = await shop.GetLineIdAsync(order.Id), QuantityRequested = 1, ReturnReasonId = reason.Id }]
        });
        created.Success.ShouldBeTrue(created.Messages.FirstOrDefault()?.Message);

        var received = await returns.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = created.ResultObject!.Id,
            AutoRestock = true,
            LineItems =
            [
                new ReceiveReturnLineItemParameters
                {
                    ReturnLineItemId = created.ResultObject.LineItems!.Single().Id, QuantityReceived = 1, Condition = ReturnLineItemCondition.New, ShouldRestock = true
                }
            ]
        });

        received.Success.ShouldBeTrue(received.Messages.FirstOrDefault()?.Message);
        (await shop.GetStockAsync()).ShouldBe("MUG 8/0, PLATE 9/1, BOWL 10/3");
    }

    /// <summary>The order waits for mugs. Two arrive, which is enough for it, also when the set needs more by now.</summary>
    [Fact]
    public async Task WaitingOrder_GoesOnWhenItsOwnPartsArrive()
    {
        var shop = await new BundleShop(_fixture).OpenAsync(allowBackorder: true);
        await shop.SetStockAsync("MUG", 2);
        await shop.SetStockAsync("PLATE", 3);
        var order = await shop.OrderAsync(units: 2);
        await PayAsync(order);
        (await _fixture.DbContext.Orders.AsNoTracking().SingleAsync()).Status.ShouldBe(OrderStatus.AwaitingStock);
        await shop.ChangeSetAsync("other quantity");

        await shop.SetStockAsync("MUG", 4);
        var mugId = await _fixture.DbContext.Products.Where(p => p.Sku == "MUG").Select(p => p.Id).SingleAsync();
        await _fixture.GetService<IBackorderPromotionService>().PromoteAwaitingStockOrdersAsync(mugId, shop.WarehouseId);

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.Orders.AsNoTracking().SingleAsync()).Status.ShouldBe(OrderStatus.ReadyToFulfill);
    }

    /// <summary>Bowls are short, but this order has none in its sets.</summary>
    [Fact]
    public async Task LatePayment_DoesNotWaitForAPartTheOrderDoesNotHave()
    {
        var shop = await new BundleShop(_fixture).OpenAsync(allowBackorder: true);
        var order = await shop.OrderAsync(units: 2);
        await Invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = order.InvoiceId, Reason = "test" });
        await shop.ChangeSetAsync("other part");
        await shop.SetStockAsync("BOWL", 1);
        await _fixture.DbContext.Invoices.ExecuteUpdateAsync(set => set
            .SetProperty(i => i.CancelledBy, "System")
            .SetProperty(i => i.CancellationReason, "Superseded by newer checkout invoice INV-2"));
        _fixture.DbContext.ChangeTracker.Clear();

        await PayAsync(order);

        var line = await _fixture.DbContext.LineItems.AsNoTracking().SingleAsync(li => li.OrderId == order.Id && li.ProductId == shop.Set.Id);
        line.ExtendedData.ShouldNotContainKey(Constants.ExtendedDataKeys.IsBackorder);
    }

    /// <summary>
    /// Three plates. The first order has reserved two. The second needs two as well and has none reserved, like a renewal
    /// on hold, so it cannot go on.
    /// </summary>
    [Theory]
    [MemberData(nameof(BundleShop.Changes), MemberType = typeof(BundleShop))]
    public async Task OtherOrder_DoesNotGetThePartsOfThisOne(string change)
    {
        var shop = await new BundleShop(_fixture).OpenAsync();
        await shop.OrderAsync(units: 2);
        var second = await shop.OrderAsync(units: 2);
        await shop.ChangeSetAsync(change);
        var plateId = await GetProductIdAsync("PLATE");
        await _fixture.DbContext.LineItems.Where(li => li.OrderId == second.Id && li.ProductId == shop.Set.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(li => li.ProductId, plateId));
        await _fixture.DbContext.ProductWarehouses.Where(row => row.ProductId == plateId)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Stock, 3).SetProperty(row => row.ReservedStock, 2));
        await using var db = _fixture.CreateDbContext();

        var order = await db.Orders.Include(o => o.LineItems).Include(o => o.Shipments).SingleAsync(o => o.Id == second.Id);

        (await OrderStock.IsShortAsync(db, order, CancellationToken.None)).ShouldBeTrue();
    }

    [Theory]
    [MemberData(nameof(BundleShop.Changes), MemberType = typeof(BundleShop))]
    public async Task StockCountOfAProvider_KnowsThePartsThisOrderHolds(string change)
    {
        var (_, order) = await OrderAndChangeAsync(change);
        var plateId = await GetProductIdAsync("PLATE");
        await using var db = _fixture.CreateDbContext();

        var reserved = await OrderStock.GetReservedAtProviderAsync(db, db.Orders, plateId, CancellationToken.None);

        reserved.ShouldContain(item => item.OrderId == order.Id && item.ProductId == plateId && item.Quantity == 2);
    }

    [Fact]
    public async Task FulfilmentProvider_IsAskedForThePartsOfTheOrder()
    {
        var (_, order) = await OrderAndChangeAsync("other part");
        var builder = _fixture.CreateDataBuilder();
        var configuration = builder.CreateFulfilmentProviderConfiguration("test-3pl", "Test 3PL");
        await builder.SaveChangesAsync();
        await _fixture.DbContext.Warehouses.ExecuteUpdateAsync(set => set.SetProperty(w => w.FulfilmentProviderConfigurationId, configuration.Id));
        await _fixture.DbContext.Orders.ExecuteUpdateAsync(set => set.SetProperty(o => o.Status, OrderStatus.ReadyToFulfill));
        _fixture.DbContext.ChangeTracker.Clear();
        FulfilmentOrderRequest? sent = null;
        var provider = new Mock<IFulfilmentProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new FulfilmentProviderMetadata { Key = "test-3pl", DisplayName = "Test 3PL", SupportsOrderSubmission = true });
        provider.Setup(p => p.SubmitOrderAsync(It.IsAny<FulfilmentOrderRequest>(), It.IsAny<CancellationToken>()))
            .Callback((FulfilmentOrderRequest request, CancellationToken _) => sent = request)
            .ReturnsAsync(FulfilmentOrderResult.Succeeded("REF-1"));
        var registered = new RegisteredFulfilmentProvider(provider.Object, configuration);
        var providers = new Mock<IFulfilmentProviderManager>();
        providers.Setup(m => m.GetConfiguredProviderAsync(configuration.Id, It.IsAny<CancellationToken>())).ReturnsAsync(registered);
        providers.Setup(m => m.GetProviderAsync("test-3pl", It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(registered);

        var result = await ActivatorUtilities.CreateInstance<FulfilmentService>(_fixture.ServiceProvider, providers.Object).SubmitOrderAsync(order.Id);

        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        sent.ShouldNotBeNull().LineItems.Select(line => (line.Sku, line.Quantity)).ShouldBe([("MUG", 4), ("PLATE", 2)], ignoreOrder: true);
        sent.LineItems.Sum(line => line.UnitPrice * line.Quantity).ShouldBe(60m, 0.05m);
    }

    /// <summary>A draft order holds the set. The hold ends, or the draft order becomes an order that is cancelled.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeldForADraftOrder_ThePartsAreFreeAgain(bool isConverted)
    {
        var shop = await new BundleShop(_fixture).OpenAsync();
        var drafts = _fixture.GetService<IDraftOrderService>();
        var address = DraftOrders.QuoteStore.Address("GB");
        var draft = await drafts.CreateAsync(new CreateDraftOrderDto
        {
            CustomerEmail = "buyer@example.com",
            CurrencyCode = "GBP",
            BillingAddress = address,
            ShippingAddress = address,
            ReserveInventory = true,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = shop.Set.Id, WarehouseId = shop.WarehouseId, Sku = "SET", Name = "Set", Quantity = 2, UnitPrice = 30m, LineItemType = LineItemType.Product
                }
            ]
        });
        draft.Success.ShouldBeTrue(string.Join("; ", draft.Messages.Select(m => m.Message)));
        (await shop.GetStockAsync()).ShouldBe(Ordered);
        await shop.ChangeSetAsync("other part");

        if (isConverted)
        {
            var converted = await drafts.ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draft.ResultObject!.Id });
            converted.Success.ShouldBeTrue(converted.Messages.FirstOrDefault()?.Message);
            (await shop.GetStockAsync()).ShouldBe(Ordered);
            await Invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = converted.ResultObject!.Id, Reason = "test" });
        }
        else
        {
            (await drafts.EndInventoryHoldAsync(draft.ResultObject!.Id)).ShouldNotBeNull();
        }

        (await shop.GetStockAsync()).ShouldBe(NothingOrdered);
    }

    /// <summary>
    /// The set is packed already. It cannot become a bundle of separate parts while an order still has the stock of the set
    /// itself.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PackedSetOnAnOpenOrder_CannotBecomeSeparateParts(bool trackStock)
    {
        var shop = await new BundleShop(_fixture).OpenWithPackedSetAsync(trackStock);
        var order = await shop.OrderAsync(units: 2);
        var ordered = $"MUG 10/0, PLATE 10/1, BOWL 10/3, SET 10/{(trackStock ? 2 : 0)}";
        (await shop.GetStockAsync()).ShouldBe(ordered);

        (await shop.SendAsPartsAsync()).ShouldNotBeNull().ShouldContain("because it is on 1 open order.");

        await Invoices.CancelOrderAsync(order.Id, "test");
        (await shop.GetStockAsync()).ShouldBe("MUG 10/0, PLATE 10/1, BOWL 10/3, SET 10/0");
        (await shop.SendAsPartsAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task PackedSetHeldForADraftOrder_CannotBecomeSeparateParts()
    {
        var shop = await new BundleShop(_fixture).OpenWithPackedSetAsync(trackStock: true);
        await _fixture.DbContext.ProductWarehouses
            .Where(row => row.ProductId == shop.Set.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ReservedStock, 1));

        (await shop.SendAsPartsAsync()).ShouldNotBeNull().ShouldContain("because some of it is reserved");
    }

    [Fact]
    public async Task ModeThatDoesNotExist_IsNotSaved()
    {
        var shop = await new BundleShop(_fixture).OpenAsync();

        (await shop.SetModeAsync((BundleFulfilmentMode)20)).ShouldBe("Unsupported bundle fulfilment mode.");
    }

    /// <summary>Staff call the set packed by mistake. The open order knows its parts, so they can put it right.</summary>
    [Fact]
    public async Task SetThatWasSoldAsParts_CanBecomeThatAgain()
    {
        var (shop, _) = await OrderAndChangeAsync("packed set");

        (await shop.SendAsPartsAsync()).ShouldBeNull();
        (await shop.GetStockAsync()).ShouldBe(Ordered);
    }

    private Task<Guid> GetProductIdAsync(string sku) =>
        _fixture.DbContext.Products.Where(p => p.Sku == sku).Select(p => p.Id).SingleAsync();

    private IInvoiceService Invoices => _fixture.GetService<IInvoiceService>();

    private async Task<(BundleShop Shop, Order Order)> OrderAndChangeAsync(string change)
    {
        var shop = await new BundleShop(_fixture).OpenAsync();
        var order = await shop.OrderAsync(units: 2);
        (await shop.GetStockAsync()).ShouldBe(Ordered);
        await shop.ChangeSetAsync(change);
        return (shop, order);
    }

    private async Task PayAsync(Order order)
    {
        var total = await _fixture.DbContext.Invoices.Where(i => i.Id == order.InvoiceId).Select(i => i.Total).SingleAsync();
        (await _fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = order.InvoiceId, ProviderAlias = "stripe", TransactionId = $"pi_{order.Id:N}", Amount = total
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task SetStatusAsync(Order order, OrderStatus status)
    {
        var result = await Invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters { OrderId = order.Id, NewStatus = status });
        result.ResultObject.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task EditAsync(Order order, EditInvoiceDto request)
    {
        var result = await _fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters { InvoiceId = order.InvoiceId, Request = request });
        result.Success.ShouldBeTrue(result.ErrorMessage);
        _fixture.DbContext.ChangeTracker.Clear();
    }
}
