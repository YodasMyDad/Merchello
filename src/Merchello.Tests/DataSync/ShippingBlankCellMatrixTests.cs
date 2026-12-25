using Merchello.Core.DataSync.Models;
using Merchello.Tests.TestInfrastructure;

namespace Merchello.Tests.DataSync;

public class ShippingBlankCellMatrixTests(ServiceTestFixture fixture) : BlankCellMatrixTestBase(fixture)
{
    private protected override BlankCellSource Source { get; } =
        new(DataSyncEntityType.Shipping, "Shipping Option", (fixture, _) => new ShippingImportSafetyTests(fixture).SeedAsync());
}
