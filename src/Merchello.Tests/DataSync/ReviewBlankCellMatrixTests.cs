using Merchello.Core.DataSync.Models;
using Merchello.Tests.TestInfrastructure;

namespace Merchello.Tests.DataSync;

public class ReviewBlankCellMatrixTests(ServiceTestFixture fixture) : BlankCellMatrixTestBase(fixture)
{
    private protected override BlankCellSource Source { get; } =
        new(DataSyncEntityType.Reviews, "reviewer_name", (fixture, _) => new ReviewImportSafetyTests(fixture).SeedReviewsAsync());
}
