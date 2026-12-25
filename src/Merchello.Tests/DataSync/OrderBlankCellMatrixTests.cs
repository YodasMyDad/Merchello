using Merchello.Core.DataSync.Models;
using Merchello.Tests.TestInfrastructure;

namespace Merchello.Tests.DataSync;

public class OrderBlankCellMatrixTests(ServiceTestFixture fixture) : BlankCellMatrixTestBase(fixture)
{
    private protected override BlankCellSource Source { get; } =
        new(DataSyncEntityType.Orders, "Name", (fixture, _) => new OrderImportSafetyTests(fixture).SeedAsync());
}
