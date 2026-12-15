using System.Data;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Data.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;

namespace Merchello.Core.Sqlite;

/// <summary>
/// SQLite implementation of IMerchelloMigrationProvider.
/// Handles executing EF Core migrations for SQLite databases.
/// </summary>
public class SqliteMigrationProvider(
    IOptionsMonitor<ConnectionStrings> connectionStrings,
    ILogger<SqliteMigrationProvider> logger)
    : IMerchelloMigrationProvider
{
    public string ProviderName => "Microsoft.Data.Sqlite";

    public async Task<IReadOnlyList<string>> GetAppliedMigrationsAsync(CancellationToken cancellationToken = default)
    {
        var connectionString = ResolveConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("SQLite connection string is empty; cannot inspect applied Merchello migrations.");
        }

        var optionsBuilder = new DbContextOptionsBuilder<MerchelloDbContext>();
        optionsBuilder.UseSqlite(
            connectionString,
            x => x.MigrationsAssembly(GetType().Assembly.FullName));

        await using var context = new MerchelloDbContext(optionsBuilder.Options);
        var merchelloMigrations = context.Database
            .GetMigrations()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var applied = await context.Database.GetAppliedMigrationsAsync(cancellationToken);
        return applied
            .Where(merchelloMigrations.Contains)
            .ToList();
    }

    public async Task MigrateAsync(CancellationToken cancellationToken = default)
    {
        var connectionString = ResolveConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            logger.LogWarning("SQLite connection string is empty; skipping Merchello migrations.");
            return;
        }

        // Create a DbContext with the correct MigrationsAssembly setting
        var optionsBuilder = new DbContextOptionsBuilder<MerchelloDbContext>();
        optionsBuilder.UseSqlite(
            connectionString,
            x => x.MigrationsAssembly(GetType().Assembly.FullName));

        await using var context = new MerchelloDbContext(optionsBuilder.Options);
        await context.Database.MigrateAsync(cancellationToken);
        await ApplySqliteConcurrencyPragmasAsync(context, cancellationToken);
    }

    private string? ResolveConnectionString()
    {
        var raw = connectionStrings.CurrentValue.ConnectionString;
        return string.IsNullOrWhiteSpace(raw) ? raw : MerchelloDbContext.ResolveDataDirectory(raw);
    }

    private async Task ApplySqliteConcurrencyPragmasAsync(
        MerchelloDbContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            // Persist WAL journaling mode on the SQLite database file.
            // This improves read concurrency when background jobs/imports are writing.
            await context.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to enable SQLite WAL mode. Continuing with existing journal mode.");
        }

        await EnsureMerchelloWriteLockRowAsync(context, cancellationToken);
    }

    private async Task EnsureMerchelloWriteLockRowAsync(
        MerchelloDbContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var connection = context.Database.GetDbConnection();
            var shouldClose = connection.State != ConnectionState.Open;
            if (shouldClose)
            {
                await context.Database.OpenConnectionAsync(cancellationToken);
            }

            try
            {
                await using var checkCommand = connection.CreateCommand();
                checkCommand.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'umbracoLock' LIMIT 1;";
                var exists = await checkCommand.ExecuteScalarAsync(cancellationToken);
                if (exists is null or DBNull)
                {
                    return;
                }

                await context.Database.ExecuteSqlRawAsync(
                    $"INSERT OR IGNORE INTO umbracoLock (id, value, name) VALUES ({MerchelloSqliteLocks.WriteLockId}, 1, '{MerchelloSqliteLocks.WriteLockName}');",
                    cancellationToken);
                MerchelloEfCoreScopeExtensions.NotifyUmbracoLockSeeded(connection.DataSource);
            }
            finally
            {
                if (shouldClose)
                {
                    await context.Database.CloseConnectionAsync();
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Unable to seed Merchello SQLite write lock row ({LockId}) in umbracoLock. Runtime self-heal will retry on first write.",
                MerchelloSqliteLocks.WriteLockId);
        }
    }
}
