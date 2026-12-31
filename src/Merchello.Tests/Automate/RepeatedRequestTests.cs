using Merchello.Core.Accounting.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Notifications.DiscountNotifications;
using Merchello.Core.Notifications.GiftCard;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Warehouses.Services;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Automate;

/// <summary>
/// An automation that has to try again asks for the same record. The services answer with the record that exists, and
/// the emails and webhooks of the first request are not sent again.
/// </summary>
[Collection("Integration Tests")]
public class RepeatedRequestTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly IServiceProvider _services;
    private readonly RecordingNotificationPublisher _publisher;
    private readonly Guid _id = Guid.NewGuid();

    public RepeatedRequestTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _services = fixture.CreateScope().ServiceProvider;
        _publisher = new RecordingNotificationPublisher(_services.GetRequiredService<IMerchelloNotificationPublisher>());
    }

    [Fact]
    public async Task GiftCard_SameIdTwice_IsIssuedOnce()
    {
        var service = ActivatorUtilities.CreateInstance<GiftCardService>(_services, _publisher);
        Task<CrudResult<Merchello.Core.GiftCards.Models.GiftCard>> Issue() => service.CreateGiftCardAsync(
            new CreateGiftCardParameters { RequestedId = _id, InitialBalance = 25m, CurrencyCode = "GBP", ActivateImmediately = true });

        var first = await Issue();
        var second = await Issue();

        AssertRepeated(first, second);
        second.ResultObject!.Id.ShouldBe(_id);
        second.ResultObject.Code.ShouldBe(first.ResultObject!.Code);
        (await _fixture.DbContext.GiftCards.CountAsync()).ShouldBe(1);
        (await _fixture.DbContext.GiftCardTransactions.CountAsync()).ShouldBe(1);
        _publisher.Published.OfType<GiftCardCreatedNotification>().Count().ShouldBe(1);
    }

    [Fact]
    public async Task Discount_SameIdTwice_IsCreatedOnce()
    {
        var service = ActivatorUtilities.CreateInstance<DiscountService>(_services, _publisher);
        Task<CrudResult<Discount>> Create(string code) => service.CreateAsync(new CreateDiscountParameters
        {
            RequestedId = _id,
            Name = "Win-back",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = code,
            ValueType = DiscountValueType.Percentage,
            Value = 10m
        });

        var first = await Create("FIRST-1");
        var second = await Create("SECOND-2");

        AssertRepeated(first, second);
        second.ResultObject!.Code.ShouldBe("FIRST-1");
        (await _fixture.DbContext.Discounts.CountAsync()).ShouldBe(1);
        _publisher.Published.OfType<DiscountCreatedNotification>().Count().ShouldBe(1);
    }

    /// <summary>
    /// A sale between the two attempts must stay: setting the stock again would bring the sold items back.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stock_SameMovementTwice_ChangesTheStockOnce(bool setAbsolute)
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Warehouse", "GB");
        var product = data.CreateProduct();
        data.CreateProductWarehouse(product, warehouse, 10);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var service = ActivatorUtilities.CreateInstance<WarehouseService>(_services, _publisher);
        Task<CrudResult<bool>> Change(Guid movementId) => setAbsolute
            ? service.SetProductStock(new SetProductStockParameters
            { ProductId = product.Id, WarehouseId = warehouse.Id, Stock = 15, MovementId = movementId })
            : service.AdjustStock(new StockAdjustmentParameters
            { ProductId = product.Id, WarehouseId = warehouse.Id, Adjustment = 5, MovementId = movementId });

        var first = await Change(_id);
        await _fixture.DbContext.ProductWarehouses.ExecuteUpdateAsync(s => s.SetProperty(w => w.Stock, 12));
        var second = await Change(_id);

        AssertRepeated(first, second);
        second.ResultObject.ShouldBeTrue();
        (await GetStockAsync()).ShouldBe(12);
        (await _fixture.DbContext.InventoryMovements.CountAsync()).ShouldBe(1);
        _publisher.Published.OfType<StockAdjustedNotification>().Count().ShouldBe(1);

        (await Change(Guid.NewGuid())).Success.ShouldBeTrue();
        (await GetStockAsync()).ShouldBe(setAbsolute ? 15 : 17);
    }

    /// <summary>
    /// Setting the stock to the number it already has is recorded as well, so that a repeat after a sale is recognised.
    /// </summary>
    [Fact]
    public async Task Stock_SetToTheSameNumber_IsNotSetAgainAfterASale()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Warehouse", "GB");
        var product = data.CreateProduct();
        data.CreateProductWarehouse(product, warehouse, 15);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var service = ActivatorUtilities.CreateInstance<WarehouseService>(_services, _publisher);
        Task<CrudResult<bool>> Set(Guid? movementId) => service.SetProductStock(
            new SetProductStockParameters { ProductId = product.Id, WarehouseId = warehouse.Id, Stock = 15, MovementId = movementId });

        (await Set(null)).Success.ShouldBeTrue();
        (await _fixture.DbContext.InventoryMovements.CountAsync()).ShouldBe(0);

        var first = await Set(_id);
        await _fixture.DbContext.ProductWarehouses.ExecuteUpdateAsync(s => s.SetProperty(w => w.Stock, 12));
        var second = await Set(_id);

        AssertRepeated(first, second);
        (await GetStockAsync()).ShouldBe(12);
        (await _fixture.DbContext.InventoryMovements.SingleAsync()).QuantityDelta.ShouldBe(0);
        _publisher.Published.OfType<StockAdjustedNotification>().ShouldBeEmpty();
    }

    private Task<int> GetStockAsync() => _fixture.DbContext.ProductWarehouses.AsNoTracking().Select(w => w.Stock).SingleAsync();

    private static void AssertRepeated<T>(CrudResult<T> first, CrudResult<T> second)
    {
        first.Success.ShouldBeTrue();
        first.Messages.ShouldNotContain(m => m.ResultMessageType == ResultMessageType.Warning);
        second.Success.ShouldBeTrue();
        second.Messages.Single(m => m.ResultMessageType == ResultMessageType.Warning).Message!.ShouldContain("earlier attempt");
    }
}
