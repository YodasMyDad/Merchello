using Merchello.Core.DataSync.Models;
using Merchello.Tests.TestInfrastructure;

namespace Merchello.Tests.DataSync;

public class InventoryBlankCellMatrixTests(ServiceTestFixture fixture) : BlankCellMatrixTestBase(fixture)
{
    private protected override BlankCellSource Source { get; } =
        new(DataSyncEntityType.Inventory, "SKU", (fixture, _) => new InventoryImportSafetyTests(fixture).SeedAwkwardStockAsync());
}
