using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Products;

/// <summary>
/// Several items leave stock together. Those that were never reserved may not use what other orders have reserved.
/// </summary>
[Collection("Integration Tests")]
public class StockAllocatorTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private Guid _warehouseId;

    public StockAllocatorTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(3, 0, true, 7, 1)]
    [InlineData(5, 3, true, 5, 2)] // 2 reserved ones, and 3 of the 6 that are free
    [InlineData(8, 6, true, 2, 2)]
    [InlineData(8, 7, false, 10, 4)] // One more than is free
    [InlineData(11, 0, false, 10, 4)]
    public async Task UnreservedItems_OnlyUseFreeStock(int quantity, int unreserved, bool isTaken, int stock, int reserved)
    {
        var product = await SeedAsync("A", stock: 10, reserved: 4);

        (await AllocateAsync((product, quantity, unreserved))).ShouldBe(isTaken);

        (await ReadAsync(product)).ShouldBe((stock, reserved));
    }

    [Fact]
    public async Task OneItemIsMissing_NothingLeaves()
    {
        var enough = await SeedAsync("A", stock: 5, reserved: 2);
        var missing = await SeedAsync("B", stock: 1, reserved: 1);

        (await AllocateAsync((enough, 2, 0), (missing, 1, 1))).ShouldBeFalse();

        (await ReadAsync(enough)).ShouldBe((5, 2));
        (await ReadAsync(missing)).ShouldBe((1, 1));
        (await _fixture.DbContext.InventoryMovements.CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task BundleAndItsPart_AreCountedTogether()
    {
        var part = await SeedAsync("PART", stock: 5, reserved: 5);
        var kit = await SeedAsync("KIT", stock: 0, reserved: 0);
        await _fixture.DbContext.Products.Where(p => p.Id == kit).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.IsBundle, true)
            .SetProperty(p => p.BundleFulfilmentMode, BundleFulfilmentMode.ExplodeComponents));
        _fixture.DbContext.ProductBundleComponents.Add(new ProductBundleComponent { BundleProductId = kit, ComponentProductId = part, Quantity = 2 });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        (await AllocateAsync((kit, 2, 0), (part, 2, 0))).ShouldBeFalse();
        (await ReadAsync(part)).ShouldBe((5, 5));

        (await AllocateAsync((kit, 2, 0), (part, 1, 0))).ShouldBeTrue();
        (await ReadAsync(part)).ShouldBe((0, 0));
    }

    private async Task<bool> AllocateAsync(params (Guid ProductId, int Quantity, int Unreserved)[] items) =>
        (await _fixture.GetService<IInventoryService>().AllocateStockAsync(new AllocateStockParameters
        {
            WarehouseId = _warehouseId,
            Items = [.. items.Select(item => new AllocateStockItem
            {
                ProductId = item.ProductId,
                Quantity = item.Quantity,
                UnreservedQuantity = item.Unreserved
            })]
        })).ResultObject;

    private async Task<Guid> SeedAsync(string name, int stock, int reserved)
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = await _fixture.DbContext.Warehouses.FirstOrDefaultAsync() ?? data.CreateWarehouse("Warehouse", "GB");
        var product = data.CreateProduct(name, data.CreateProductRoot(name));
        data.CreateProductWarehouse(product, warehouse, stock: stock, reservedStock: reserved, trackStock: true);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        _warehouseId = warehouse.Id;
        return product.Id;
    }

    private async Task<(int Stock, int Reserved)> ReadAsync(Guid productId)
    {
        var row = await _fixture.DbContext.ProductWarehouses.AsNoTracking().SingleAsync(pw => pw.ProductId == productId);
        return (row.Stock, row.ReservedStock);
    }
}
