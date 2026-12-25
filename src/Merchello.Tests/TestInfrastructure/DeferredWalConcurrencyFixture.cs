using Merchello.Core.Data;
using Merchello.Tests.TestInfrastructure.Databases;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// A production-like SQLite database (<see cref="SqliteTestDatabase"/>) for tests that build their own services.
/// Use <see cref="ServiceTestFixture"/> when the test needs Merchello's service container.
/// </summary>
public sealed class DeferredWalConcurrencyFixture : IDisposable
{
    private readonly SqliteTestDatabase _database;

    private DeferredWalConcurrencyFixture(SqliteTestDatabase database)
    {
        _database = database;
        ScopeProvider = database.CreateScopeProvider(CreateDbContext);
    }

    public IEFCoreScopeProvider<MerchelloDbContext> ScopeProvider { get; }

    public static Task<DeferredWalConcurrencyFixture> CreateAsync(int defaultTimeoutSeconds = 10)
        => Task.Run(() => new DeferredWalConcurrencyFixture(new SqliteTestDatabase(defaultTimeoutSeconds)));

    public MerchelloDbContext CreateDbContext() => _database.CreateDbContext();

    public void Dispose() => _database.Dispose();
}
