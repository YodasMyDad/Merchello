using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.DraftOrders;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// Orders that staff type in themselves, with items that are not in the catalog.
/// </summary>
[Collection("Integration Tests")]
public class ManualOrderCustomItemTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly QuoteStore _store;

    public ManualOrderCustomItemTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _store = new QuoteStore(fixture);
    }

    public void Dispose() => _store.Dispose();

    [Fact]
    public async Task ItemsGoOutFromTheWarehouseAndWithTheDeliveryStaffChose_WithTheirAddons()
    {
        var (first, second) = await CreateWarehousesAsync();

        var invoice = await CreateAsync(
            Item("DESK", 100m, first.Id, first.ShippingOptions.Single().Id, addon: 15m),
            Item("LAMP", 40m, second.Id, second.ShippingOptions.Single().Id),
            Item("CHAIR", 60m, first.Id, first.ShippingOptions.Single().Id),
            Item("COLLECTED", 10m, second.Id, null));

        var orders = invoice.Orders!.Select(x => (x.WarehouseId, x.ShippingOptionId, x.ShippingCost, Skus: string.Join(',', x.LineItems!.Select(l => l.Sku).Order()))).ToList();
        orders.ShouldBe(
        [
            (first.Id, first.ShippingOptions.Single().Id, 7m, "CHAIR,DESK,DESK-ADDON"),
            (second.Id, second.ShippingOptions.Single().Id, 9m, "LAMP"),
            (second.Id, Guid.Empty, 0m, "COLLECTED")
        ], ignoreOrder: true);
        var addon = invoice.Orders!.SelectMany(x => x.LineItems!).Single(x => x.LineItemType == LineItemType.Addon);
        addon.DependantLineItemSku.ShouldBe("DESK");
        invoice.SubTotal.ShouldBe(225m);
        invoice.Tax.ShouldBe(48.20m, "20% of the items and of the delivery");
        invoice.Total.ShouldBe(225m + 16m + 48.20m);
    }

    [Fact]
    public async Task DeliveryOfAnotherWarehouse_IsRefused()
    {
        var (first, second) = await CreateWarehousesAsync();

        var result = await _fixture.GetService<IInvoiceService>().CreateManualOrderAsync(
            Order(Item("DESK", 100m, first.Id, second.ShippingOptions.Single().Id)), null, "Staff");

        result.Success.ShouldBeFalse();
        await using var db = _fixture.CreateDbContext();
        (await db.Invoices.CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task NothingChosen_OneOrderFromTheDefaultWarehouse_WithoutADeliveryCharge()
    {
        await CreateWarehousesAsync();

        var invoice = await CreateAsync(Item("DESK", 100m, null, null), Item("LAMP", 40m, null, null));

        var order = invoice.Orders.ShouldHaveSingleItem();
        order.ShippingCost.ShouldBe(0m);
        order.ShippingOptionId.ShouldNotBe(Guid.Empty);
        (invoice.SubTotal, invoice.Tax, invoice.Total).ShouldBe((140m, 28m, 168m));
    }

    private async Task<(Warehouse First, Warehouse Second)> CreateWarehousesAsync()
    {
        // Makes the tax group and a warehouse too
        await _store.CreateQuoteAsync(false, false, "GBP", "shop rate");
        var data = _fixture.CreateDataBuilder();
        var first = data.CreateWarehouse("First", "GB");
        var second = data.CreateWarehouse("Second", "GB");
        data.CreateShippingOption("Van", first, fixedCost: 7m);
        data.CreateShippingOption("Post", second, fixedCost: 9m);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        await using var db = _fixture.CreateDbContext();
        var all = await db.Warehouses.AsNoTracking().Include(x => x.ShippingOptions).ToListAsync();
        return (all.Single(x => x.Id == first.Id), all.Single(x => x.Id == second.Id));
    }

    private AddCustomItemDto Item(string sku, decimal price, Guid? warehouseId, Guid? shippingOptionId, decimal? addon = null) => new()
    {
        Name = sku, Sku = sku, Price = price, Quantity = 1, TaxGroupId = _store.TaxGroupId, IsPhysicalProduct = true,
        WarehouseId = warehouseId, ShippingOptionId = shippingOptionId,
        Addons = addon is { } extra ? [new CustomItemAddonDto { Key = "Finish", Value = "Oak", PriceAdjustment = extra, SkuSuffix = "ADDON" }] : []
    };

    private static CreateManualOrderDto Order(params AddCustomItemDto[] items) => new()
    {
        BillingAddress = QuoteStore.Address("GB"), CustomItems = [.. items]
    };

    private async Task<Invoice> CreateAsync(params AddCustomItemDto[] items)
    {
        var result = await _fixture.GetService<IInvoiceService>().CreateManualOrderAsync(Order(items), null, "Staff");
        result.Success.ShouldBeTrue(result.ErrorMessage);
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(x => x.Orders!).ThenInclude(x => x.LineItems).SingleAsync();
    }
}
