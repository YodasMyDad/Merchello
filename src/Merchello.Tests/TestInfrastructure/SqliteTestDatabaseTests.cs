using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Tests.TestInfrastructure.Databases;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Proves that the shared SQLite test database behaves like production, so a race test built on it can fail.
/// </summary>
public sealed class SqliteTestDatabaseTests : IDisposable
{
    private const int SqliteBusy = 5;

    private readonly DeferredWalConcurrencyFixture _database = DeferredWalConcurrencyFixture.CreateAsync().GetAwaiter().GetResult();

    [Fact]
    public async Task ReadThenWriteWithoutTheWriteLock_FailsWhenAnotherScopeWroteInBetween()
    {
        var id = await AddTaxGroupAsync();

        using var staleScope = _database.ScopeProvider.CreateScope();
        var exception = await Should.ThrowAsync<DbUpdateException>(() => staleScope.ExecuteWithContextAsync<Task>(async db =>
        {
            var taxGroup = await db.TaxGroups.SingleAsync(x => x.Id == id);
            await OnSeparateFlow(() => AddOneToRateAsync(id));

            taxGroup.TaxPercentage++;
            await db.SaveChangesAsync();
        }));

        exception.InnerException.ShouldBeOfType<SqliteException>().SqliteErrorCode.ShouldBe(SqliteBusy);
    }

    [Fact]
    public async Task WriteScopes_RunningTogether_LoseNoUpdate()
    {
        const int writers = 8;
        var id = await AddTaxGroupAsync();

        await ConcurrentTestHelper.RunConcurrentlyAsync(writers, async _ =>
        {
            await AddOneToRateAsync(id);
            return true;
        });

        await using var db = _database.CreateDbContext();
        (await db.TaxGroups.SingleAsync(x => x.Id == id)).TaxPercentage.ShouldBe(writers);
    }

    [Fact]
    public async Task NestedScopeThatIsNotCompleted_RollsBackTheOuterScope()
    {
        using (var outer = _database.ScopeProvider.CreateScope())
        {
            await outer.ExecuteWithContextAsync<Task>(async db =>
            {
                db.TaxGroups.Add(new TaxGroup { Id = Guid.NewGuid(), Name = "Outer" });
                await db.SaveChangesAsync();
            });

            using (var inner = _database.ScopeProvider.CreateScope())
            {
                var visibleToInner = await inner.ExecuteWithContextAsync(db => db.TaxGroups.CountAsync());
                visibleToInner.ShouldBe(1);
            }

            outer.Complete();
        }

        await using var verification = _database.CreateDbContext();
        (await verification.TaxGroups.CountAsync()).ShouldBe(0);
    }

    [Fact]
    public void FileThatIsStillOpen_IsDeletedLater()
    {
        var database = new SqliteTestDatabase();
        using (File.OpenRead(database.FilePath))
        {
            database.Dispose();
            File.Exists(database.FilePath).ShouldBe(OperatingSystem.IsWindows());
        }

        SqliteTestDatabase.DeleteHeldFiles();

        File.Exists(database.FilePath).ShouldBeFalse();
    }

    public void Dispose() => _database.Dispose();

    private async Task<Guid> AddTaxGroupAsync()
    {
        var taxGroup = new TaxGroup { Id = Guid.NewGuid(), Name = "Standard" };
        await using var db = _database.CreateDbContext();
        db.TaxGroups.Add(taxGroup);
        await db.SaveChangesAsync();
        return taxGroup.Id;
    }

    private async Task AddOneToRateAsync(Guid id)
    {
        using var scope = _database.ScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var taxGroup = await db.TaxGroups.SingleAsync(x => x.Id == id);
            taxGroup.TaxPercentage++;
            await db.SaveChangesAsync();
        });
        scope.Complete();
    }

    /// <summary>Runs work as another request would: outside the ambient scope of the caller.</summary>
    private static Task OnSeparateFlow(Func<Task> work)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(work);
        }
    }
}
