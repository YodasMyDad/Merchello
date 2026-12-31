using Merchello.Core.DataSync.Models;
using Merchello.Tests.TestInfrastructure;

namespace Merchello.Tests.DataSync;

public class CustomerBlankCellMatrixTests(ServiceTestFixture fixture) : BlankCellMatrixTestBase(fixture)
{
    private protected override BlankCellSource Source { get; } =
        new(DataSyncEntityType.Customers, "Email", (fixture, _) => new CustomerImportSafetyTests(fixture).SeedAsync());
}
