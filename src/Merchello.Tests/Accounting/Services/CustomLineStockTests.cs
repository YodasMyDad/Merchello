using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// A custom line or a gift card may name a product. Checkout does not ship such a line, so it reserves nothing for it. The
/// order never waits for that product, and does not touch what other customers have reserved of it.
/// </summary>
[Collection("Integration Tests")]
public class CustomLineStockTests : IClassFixture<ServiceTestFixture>
{
    private const int Stock = 10;
    private const int ReservedByOthers = 4;
    private const int Units = 2;

    private readonly ServiceTestFixture _fixture;

    public CustomLineStockTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task OrderIsCancelled_FreesNothing()
    {
        var order = await CreateOrderAsync();

        await Invoices.CancelOrderAsync(order.Id, "test");

        await AssertStockAsync(Stock, ReservedByOthers);
    }

    [Fact]
    public async Task OrderIsSent_TakesFreeStock()
    {
        var order = await CreateOrderAsync();

        var created = await _fixture.GetService<IShipmentService>().CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = order.Id,
            LineItems = new Dictionary<Guid, int> { [order.LineItems!.Single().Id] = Units }
        });

        created.Success.ShouldBeTrue();
        await AssertStockAsync(Stock - Units, ReservedByOthers);
    }

    [Theory]
    [InlineData(LineItemType.Custom, Stock)]
    [InlineData(LineItemType.Custom, ReservedByOthers)]
    [InlineData(LineItemType.GiftCard, ReservedByOthers)]
    public async Task OrderGoesOn_AlsoWhenTheProductIsSoldOut_AndReservesNothing(LineItemType type, int stock)
    {
        var order = await CreateOrderAsync(type, stock);

        var result = await SetStatusAsync(order, OrderStatus.Processing);

        result.ResultObject.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        await AssertStockAsync(stock, ReservedByOthers);
        await Invoices.CancelOrderAsync(order.Id, "test");
        await AssertStockAsync(stock, ReservedByOthers);
    }

    [Theory]
    [InlineData(LineItemType.Custom)]
    [InlineData(LineItemType.GiftCard)]
    public async Task HoldIsReleased_ProductIsSoldOut_OrderIsReady(LineItemType type)
    {
        var order = await CreateOrderAsync(type, ReservedByOthers);
        var holds = _fixture.GetService<IOrderHoldService>();
        await holds.PlaceAsync(new PlaceOrderHoldParameters { OrderId = order.Id, Reason = "Check" });
        var hold = (await holds.GetHoldsAsync(order.InvoiceId)).ShouldHaveSingleItem();
        hold.Warnings.ShouldNotContain(OrderHoldWarning.MissingStock);

        await holds.ReleaseAsync(new ReleaseOrderHoldParameters
        {
            OrderId = order.Id,
            HoldVersion = hold.Version,
            AcknowledgedWarnings = [.. hold.Warnings],
            Reason = "Checked"
        });

        await using var db = _fixture.CreateDbContext();
        (await db.Orders.Where(o => o.Id == order.Id).Select(o => o.Status).SingleAsync()).ShouldBe(OrderStatus.ReadyToFulfill);
        await AssertStockAsync(ReservedByOthers, ReservedByOthers);
    }

    /// <summary>The status takes what is free. When nothing is, it warns, and what others have reserved stays theirs.</summary>
    [Theory]
    [InlineData(Stock, Stock - Units, false)]
    [InlineData(ReservedByOthers, ReservedByOthers, true)]
    public async Task OrderIsCalledShipped_TakesOnlyFreeStock(int stock, int stockAfter, bool isWarned)
    {
        var order = await CreateOrderAsync(stock: stock);
        await SetStatusAsync(order, OrderStatus.Processing);

        var result = await SetStatusAsync(order, OrderStatus.Shipped);

        result.ResultObject.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        result.Messages.Any(m => m.ResultMessageType == ResultMessageType.Warning).ShouldBe(isWarned);
        await AssertStockAsync(stockAfter, ReservedByOthers);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(1)]
    [InlineData(0)]
    public async Task LineIsEdited_ChangesNoReservation(int quantity)
    {
        var order = await CreateOrderAsync();
        var lineId = order.LineItems!.Single().Id;

        var edited = await _fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = order.InvoiceId,
            Request = quantity == 0
                ? new EditInvoiceDto { RemovedLineItems = [new RemoveLineItemDto { Id = lineId, ShouldReturnToStock = true }] }
                : new EditInvoiceDto { LineItems = [new EditLineItemDto { Id = lineId, Quantity = quantity, ShouldReturnToStock = true }] }
        });

        edited.Success.ShouldBeTrue(edited.ErrorMessage);
        await AssertStockAsync(Stock, ReservedByOthers);
    }

    private IInvoiceService Invoices => _fixture.GetService<IInvoiceService>();

    private async Task<CrudResult<bool>> SetStatusAsync(Order order, OrderStatus status)
    {
        var result = await Invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters { OrderId = order.Id, NewStatus = status });
        _fixture.DbContext.ChangeTracker.Clear();
        return result;
    }

    private async Task<Order> CreateOrderAsync(LineItemType type = LineItemType.Custom, int stock = Stock)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        warehouse.SetServiceRegions([new WarehouseServiceRegion { CountryCode = "GB" }]);
        var root = builder.CreateProductRoot("Chair", builder.CreateTaxGroup("Standard", 20m));
        var product = builder.CreateProduct("Chair", root, price: 25m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: stock, reservedStock: ReservedByOthers, trackStock: true);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var checkout = _fixture.GetService<ICheckoutService>();
        var basket = checkout.CreateBasket("GBP");
        var line = checkout.CreateLineItem(product, Units);
        line.LineItemType = type;
        await checkout.AddToBasketAsync(basket, line, "GB");
        if (basket.LineItems.Count == 0)
        {
            basket.LineItems.Add(line); // A sold-out product cannot be added in the shop.
        }

        var result = await Invoices.CreateOrderFromBasketAsync(
            basket,
            new CheckoutSession
            {
                BasketId = basket.Id,
                BillingAddress = builder.CreateTestAddress(email: "john@example.com", countryCode: "GB"),
                ShippingAddress = builder.CreateTestAddress(email: "john@example.com", countryCode: "GB")
            });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(message => message.Message)));
        _fixture.DbContext.ChangeTracker.Clear();

        var order = result.ResultObject!.Orders!.Single();
        order.LineItems!.Single().ProductId.ShouldBe(product.Id);
        await AssertStockAsync(stock, ReservedByOthers);
        return order;
    }

    private async Task AssertStockAsync(int stock, int reserved)
    {
        await using var db = _fixture.CreateDbContext();
        var row = await db.ProductWarehouses.AsNoTracking().SingleAsync();
        (row.Stock, row.ReservedStock).ShouldBe((stock, reserved));
    }
}
