using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Warehouses;

[Collection("Integration Tests")]
public class InventoryMovementLedgerTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IInventoryService _inventoryService;
    private readonly IWarehouseService _warehouseService;

    public InventoryMovementLedgerTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _inventoryService = fixture.GetService<IInventoryService>();
        _warehouseService = fixture.GetService<IWarehouseService>();
    }

    [Fact]
    public async Task InventoryLifecycle_RecordsImmutableLedgerEntriesAtomically()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Ledger Warehouse", "GB");
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var root = dataBuilder.CreateProductRoot("Ledger Shirt", taxGroup);
        var product = dataBuilder.CreateProduct("Ledger Shirt M", root, price: 25m);
        product.Sku = "LDG-M";
        dataBuilder.AddWarehouseToProductRoot(root, warehouse);
        dataBuilder.CreateProductWarehouse(product, warehouse, stock: 20, reservedStock: 0, trackStock: true);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Act - Exercise all 5 inventory lifecycle transitions
        (await _inventoryService.ReserveStockAsync(product.Id, warehouse.Id, 5)).Success.ShouldBeTrue();
        (await _inventoryService.AllocateStockAsync(product.Id, warehouse.Id, 3)).Success.ShouldBeTrue();
        (await _inventoryService.ReleaseReservationAsync(product.Id, warehouse.Id, 2)).Success.ShouldBeTrue();
        (await _inventoryService.ReverseAllocationAsync(product.Id, warehouse.Id, 1)).Success.ShouldBeTrue();
        (await _inventoryService.RestoreAllocationToReservationAsync(product.Id, warehouse.Id, 2)).Success.ShouldBeTrue();

        // Assert - Verify all 5 ledger entries in chronological order
        var movements = await _fixture.DbContext.InventoryMovements
            .AsNoTracking()
            .Where(m => m.ProductId == product.Id && m.WarehouseId == warehouse.Id)
            .OrderBy(m => m.DateCreatedUtc)
            .ThenBy(m => m.Id)
            .ToListAsync();

        movements.Count.ShouldBe(5);

        // 1. Reserve 5: stock 20->20, reserved 0->5
        movements[0].MovementType.ShouldBe(InventoryMovementType.Reserved);
        movements[0].QuantityDelta.ShouldBe(0);
        movements[0].ReservedDelta.ShouldBe(5);
        movements[0].ReservedAfter.ShouldBe(5);

        // 2. Allocate 3: stock 20->17, reserved 5->2
        movements[1].MovementType.ShouldBe(InventoryMovementType.Allocated);
        movements[1].QuantityDelta.ShouldBe(-3);
        movements[1].StockBefore.ShouldBe(20);
        movements[1].StockAfter.ShouldBe(17);
        movements[1].ReservedDelta.ShouldBe(-3);
        movements[1].ReservedAfter.ShouldBe(2);

        // 3. Release 2: stock 17->17, reserved 2->0
        movements[2].MovementType.ShouldBe(InventoryMovementType.ReservationReleased);
        movements[2].QuantityDelta.ShouldBe(0);
        movements[2].ReservedDelta.ShouldBe(-2);
        movements[2].ReservedAfter.ShouldBe(0);

        // 4. Reverse allocation 1: stock 17->18, reserved 0->0
        movements[3].MovementType.ShouldBe(InventoryMovementType.AllocationReversed);
        movements[3].QuantityDelta.ShouldBe(1);
        movements[3].StockBefore.ShouldBe(17);
        movements[3].StockAfter.ShouldBe(18);

        // 5. Restore allocation to reservation 2: stock 18->20, reserved 0->2
        movements[4].MovementType.ShouldBe(InventoryMovementType.AllocationRestoredToReservation);
        movements[4].QuantityDelta.ShouldBe(2);
        movements[4].ReservedDelta.ShouldBe(2);
        movements[4].StockAfter.ShouldBe(20);
        movements[4].ReservedAfter.ShouldBe(2);
    }

    [Fact]
    public async Task WarehouseStockAdjustAndTransfer_RecordsPairedLedgerAndSupportsPagedQueries()
    {
        // Arrange
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouseA = dataBuilder.CreateWarehouse("Warehouse A", "GB");
        var warehouseB = dataBuilder.CreateWarehouse("Warehouse B", "US");
        var taxGroup = dataBuilder.CreateTaxGroup("Standard", 20m);
        var root = dataBuilder.CreateProductRoot("Ledger Jacket", taxGroup);
        var product = dataBuilder.CreateProduct("Ledger Jacket L", root, price: 80m);
        product.Sku = "LDG-JKT-L";
        dataBuilder.AddWarehouseToProductRoot(root, warehouseA);
        dataBuilder.CreateProductWarehouse(product, warehouseA, stock: 0, reservedStock: 0, trackStock: true);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Act 1 - Set initial stock at Warehouse A
        var setResult = await _warehouseService.SetProductStock(new SetProductStockParameters
        {
            ProductId = product.Id,
            WarehouseId = warehouseA.Id,
            Stock = 50,
            ReorderPoint = 15,
            Reason = "Initial count",
            ActorName = "Alice Admin"
        });
        setResult.Success.ShouldBeTrue();

        // Act 2 - Adjust stock by -10 at Warehouse A
        var adjustResult = await _warehouseService.AdjustStock(new StockAdjustmentParameters
        {
            ProductId = product.Id,
            WarehouseId = warehouseA.Id,
            Adjustment = -10,
            Reason = "Damaged goods",
            ActorName = "Bob Ops"
        });
        adjustResult.Success.ShouldBeTrue();

        // Act 3 - Transfer 28 from Warehouse A to Warehouse B (leaves 12 <= reorderPoint 15 -> low stock)
        var transferResult = await _warehouseService.TransferStock(new TransferStockParameters
        {
            ProductId = product.Id,
            FromWarehouseId = warehouseA.Id,
            ToWarehouseId = warehouseB.Id,
            Quantity = 28,
            Reason = "Regional rebalancing",
            ActorName = "Carol Logistics"
        });
        transferResult.Success.ShouldBeTrue();

        // Assert - Paired TransferOut & TransferIn share the same ReferenceId
        var warehouseAMovements = await _warehouseService.GetInventoryMovementsAsync(new InventoryMovementQueryParameters
        {
            WarehouseId = warehouseA.Id,
            Page = 1,
            PageSize = 10
        });
        warehouseAMovements.TotalItems.ShouldBe(3);
        warehouseAMovements.Items[0].MovementType.ShouldBe(InventoryMovementType.TransferOut);
        warehouseAMovements.Items[0].MovementTypeLabel.ShouldBe("Transfer Out");
        warehouseAMovements.Items[0].QuantityDelta.ShouldBe(-28);
        warehouseAMovements.Items[0].StockBefore.ShouldBe(40);
        warehouseAMovements.Items[0].StockAfter.ShouldBe(12);
        warehouseAMovements.Items[0].ActorName.ShouldBe("Carol Logistics");
        warehouseAMovements.Items[0].ReferenceType.ShouldBe("Transfer");
        warehouseAMovements.Items[0].ReferenceId.ShouldNotBeNull();

        var warehouseBMovements = await _warehouseService.GetInventoryMovementsAsync(new InventoryMovementQueryParameters
        {
            WarehouseId = warehouseB.Id,
            MovementType = InventoryMovementType.TransferIn
        });
        warehouseBMovements.TotalItems.ShouldBe(1);
        warehouseBMovements.Items[0].QuantityDelta.ShouldBe(28);
        warehouseBMovements.Items[0].StockBefore.ShouldBe(0);
        warehouseBMovements.Items[0].StockAfter.ShouldBe(28);
        warehouseBMovements.Items[0].ReferenceId.ShouldBe(warehouseAMovements.Items[0].ReferenceId);

        // Assert - Paged warehouse inventory endpoint reflects updated stock and low-stock flag
        var lowStockPage = await _warehouseService.GetWarehouseInventoryPagedAsync(new WarehouseInventoryQueryParameters
        {
            WarehouseId = warehouseA.Id,
            LowStockOnly = true,
            Search = "LDG-JKT"
        });
        lowStockPage.TotalItems.ShouldBe(1);
        lowStockPage.Items[0].Stock.ShouldBe(12);
        lowStockPage.Items[0].AvailableStock.ShouldBe(12);
        lowStockPage.Items[0].IsLowStock.ShouldBeTrue();
    }
}
