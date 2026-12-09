using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.MilestoneP5;

[Collection("Integration Tests")]
public class BundlesAndInventoryIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public BundlesAndInventoryIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task SaveBundleConfig_RejectsSelfReferenceAndCycles()
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("Starter Kit");
        var kitA = data.CreateProduct("Kit A", root, price: 100m);
        var kitB = data.CreateProduct("Kit B", root, price: 50m);
        await data.SaveChangesAsync();

        var bundleService = _fixture.GetService<IProductBundleService>();

        // Self-reference rejected
        var selfRes = await bundleService.SaveBundleConfigAsync(kitA.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
            Components = [new ProductBundleComponentInputDto { ComponentProductId = kitA.Id, Quantity = 1 }]
        });
        selfRes.Success.ShouldBeFalse();

        // A -> B succeeds
        var abRes = await bundleService.SaveBundleConfigAsync(kitA.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
            Components = [new ProductBundleComponentInputDto { ComponentProductId = kitB.Id, Quantity = 2 }]
        });
        abRes.Success.ShouldBeTrue(string.Join("; ", abRes.Messages.Select(m => m.Message)));

        // B -> A cycle MUST be rejected!
        var cycleRes = await bundleService.SaveBundleConfigAsync(kitB.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
            Components = [new ProductBundleComponentInputDto { ComponentProductId = kitA.Id, Quantity = 1 }]
        });
        cycleRes.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task ExplodeComponentsBundle_CalculatesFloorStock_ReservesAtomically_AndRollsBackOnShortage()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main Hub", "US");
        var root = data.CreateProductRoot("Brew Bundle");
        var bundle = data.CreateProduct("Complete Brew Kit", root, price: 89m);
        var grinder = data.CreateProduct("Hand Grinder", root, price: 45m);
        grinder.CostOfGoods = 20m;
        var beans = data.CreateProduct("Whole Beans", root, price: 18m);
        beans.CostOfGoods = 6m;

        // Grinder: 7 available (req 2 -> 3 kits). Beans: 10 available (req 3 -> 3 kits). Floor = min(3, 3) = 3.
        data.CreateProductWarehouse(grinder, warehouse, stock: 7, trackStock: true);
        data.CreateProductWarehouse(beans, warehouse, stock: 10, trackStock: true);
        await data.SaveChangesAsync();

        var bundleService = _fixture.GetService<IProductBundleService>();
        var inventoryService = _fixture.GetService<IInventoryService>();

        var saveRes = await bundleService.SaveBundleConfigAsync(bundle.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
            Components =
            [
                new ProductBundleComponentInputDto { ComponentProductId = grinder.Id, Quantity = 2, SortOrder = 1 },
                new ProductBundleComponentInputDto { ComponentProductId = beans.Id, Quantity = 3, SortOrder = 2 }
            ]
        });
        saveRes.Success.ShouldBeTrue();
        saveRes.ResultObject!.ComputedComponentCogs.ShouldBe(20m * 2 + 6m * 3); // 58

        // Floor available stock = min(floor(7/2), floor(10/3)) = 3
        var floorStock = await inventoryService.GetAvailableStockAsync(bundle.Id, warehouse.Id);
        floorStock.ShouldBe(3);

        // Attempt to reserve 4 bundles (needs 8 grinders, 12 beans) -> MUST fail atomically without reserving either!
        var failReserve = await inventoryService.ReserveStockAsync(bundle.Id, warehouse.Id, 4);
        failReserve.Success.ShouldBeFalse();

        var grinderAfterFail = await _fixture.DbContext.ProductWarehouses.AsNoTracking()
            .FirstAsync(pw => pw.ProductId == grinder.Id && pw.WarehouseId == warehouse.Id);
        var beansAfterFail = await _fixture.DbContext.ProductWarehouses.AsNoTracking()
            .FirstAsync(pw => pw.ProductId == beans.Id && pw.WarehouseId == warehouse.Id);
        grinderAfterFail.ReservedStock.ShouldBe(0);
        beansAfterFail.ReservedStock.ShouldBe(0);

        // Reserve 2 bundles (4 grinders, 6 beans) -> succeeds & creates linked movements!
        var okReserve = await inventoryService.ReserveStockAsync(bundle.Id, warehouse.Id, 2);
        okReserve.Success.ShouldBeTrue(string.Join("; ", okReserve.Messages.Select(m => m.Message)));

        var grinderAfterRes = await _fixture.DbContext.ProductWarehouses.AsNoTracking()
            .FirstAsync(pw => pw.ProductId == grinder.Id && pw.WarehouseId == warehouse.Id);
        var beansAfterRes = await _fixture.DbContext.ProductWarehouses.AsNoTracking()
            .FirstAsync(pw => pw.ProductId == beans.Id && pw.WarehouseId == warehouse.Id);
        grinderAfterRes.ReservedStock.ShouldBe(4);
        beansAfterRes.ReservedStock.ShouldBe(6);

        // Remaining floor stock = min(floor(3/2)=1, floor(4/3)=1) = 1
        (await inventoryService.GetAvailableStockAsync(bundle.Id, warehouse.Id)).ShouldBe(1);

        var bundleMovements = await _fixture.DbContext.InventoryMovements.AsNoTracking()
            .Where(m => m.ReferenceType == "BundleLineItem")
            .ToListAsync();
        bundleMovements.Count.ShouldBeGreaterThanOrEqualTo(2);

        // Allocate 1 bundle (2 grinders, 3 beans deducted from both Stock and ReservedStock)
        var allocRes = await inventoryService.AllocateStockAsync(bundle.Id, warehouse.Id, 1);
        allocRes.Success.ShouldBeTrue();

        var grinderAfterAlloc = await _fixture.DbContext.ProductWarehouses.AsNoTracking()
            .FirstAsync(pw => pw.ProductId == grinder.Id && pw.WarehouseId == warehouse.Id);
        grinderAfterAlloc.Stock.ShouldBe(5);
        grinderAfterAlloc.ReservedStock.ShouldBe(2);

        // Release remaining 1 bundle reservation
        var relRes = await inventoryService.ReleaseReservationAsync(bundle.Id, warehouse.Id, 1);
        relRes.Success.ShouldBeTrue();

        var grinderAfterRel = await _fixture.DbContext.ProductWarehouses.AsNoTracking()
            .FirstAsync(pw => pw.ProductId == grinder.Id && pw.WarehouseId == warehouse.Id);
        grinderAfterRel.ReservedStock.ShouldBe(0);

        // Explode for packing slip / pick list
        var exploded = await bundleService.ExplodeBundleAsync(bundle.Id, bundleQuantity: 2);
        exploded.Count.ShouldBe(2);
        exploded.First(e => e.ComponentProductId == grinder.Id).TotalQuantity.ShouldBe(4);
        exploded.First(e => e.ComponentProductId == beans.Id).TotalQuantity.ShouldBe(6);
    }
}
