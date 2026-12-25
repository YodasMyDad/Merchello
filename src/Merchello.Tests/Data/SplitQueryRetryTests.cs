using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Data;

/// <summary>
/// EF Core 11 throws when rows change between the parts of a split query. Earlier versions left the changed rows out.
/// </summary>
public class SplitQueryRetryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rows_that_change_during_a_split_query_are_read_again(bool retriesSqliteLocks)
    {
        var attempts = 0;

        var result = await TransientDatabaseRetry.ExecuteAsync(
            () => ++attempts == 1 ? throw new DbQueryConcurrencyException("changed") : Task.FromResult("read"),
            NullLogger.Instance,
            "Reading an order",
            CancellationToken.None,
            retriesSqliteLocks);

        result.ShouldBe("read");
        attempts.ShouldBe(2);
    }
}
