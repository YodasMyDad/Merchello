using Merchello.Core.Data;
using Merchello.Testing.Host;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Tests.TestInfrastructure.Databases;

/// <summary>
/// One isolated, throwaway database behind <see cref="ServiceTestFixture"/>. The fixture's services are the same
/// for every database; only the provider, the way a scope opens its transaction, and the clean-up differ.
/// </summary>
internal abstract class TestDatabase : IDisposable
{
    private static readonly Lock TableNamesLock = new();
    private static string[]? _tableNames;

    private bool _disposed;

    /// <summary>Points a DbContext at this database.</summary>
    public abstract void Configure(DbContextOptionsBuilder builder);

    /// <summary>Opens the transaction of a new root scope. The default is what EF Core does for the provider.</summary>
    protected virtual IDbContextTransaction BeginScopeTransaction(MerchelloDbContext db) => db.Database.BeginTransaction();

    /// <summary>Deletes every Merchello row.</summary>
    public void DeleteAllRows()
    {
        using var db = CreateDbContext();
        DeleteAllRows(db, GetTableNames(db));
    }

    /// <summary>Deletes every row from the given tables, whatever the foreign keys between them.</summary>
    protected abstract void DeleteAllRows(MerchelloDbContext db, IReadOnlyCollection<string> tables);

    /// <summary>Removes the database. Called once.</summary>
    protected abstract void Destroy();

    /// <summary>
    /// Creates an Umbraco-like scope provider (ambient nesting, rollback without <c>Complete()</c>) on this database.
    /// </summary>
    public IEFCoreScopeProvider<MerchelloDbContext> CreateScopeProvider(Func<MerchelloDbContext> contextFactory)
        => TestEfCoreScopeProviderProxy.Create(contextFactory, BeginScopeTransaction);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Destroy();
    }

    public MerchelloDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<MerchelloDbContext>();
        Configure(options);
        return new MerchelloDbContext(options.Options);
    }

    private static string[] GetTableNames(MerchelloDbContext db)
    {
        lock (TableNamesLock)
        {
            return _tableNames ??= [.. db.Model.GetEntityTypes().Select(t => t.GetTableName()).OfType<string>().Distinct()];
        }
    }
}
