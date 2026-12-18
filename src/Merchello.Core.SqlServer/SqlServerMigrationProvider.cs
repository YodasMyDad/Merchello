using Merchello.Core.Data;
using Merchello.Core.Data.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;

namespace Merchello.Core.SqlServer;

/// <summary>
/// SQL Server implementation of IMerchelloMigrationProvider.
/// Handles executing EF Core migrations for SQL Server databases.
/// </summary>
public class SqlServerMigrationProvider(
    IOptionsMonitor<ConnectionStrings> connectionStrings,
    ILogger<SqlServerMigrationProvider>? logger = null)
    : IMerchelloMigrationProvider
{
    private static readonly TimeSpan DefaultMigrationTimeout = TimeSpan.FromMinutes(5);

    public string ProviderName => "Microsoft.Data.SqlClient";

    public async Task<IReadOnlyList<string>> GetAppliedMigrationsAsync(CancellationToken cancellationToken = default)
    {
        var connectionString = ResolveConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("SQL Server connection string is empty; cannot inspect applied Merchello migrations.");
        }

        var optionsBuilder = new DbContextOptionsBuilder<MerchelloDbContext>();
        optionsBuilder.UseSqlServer(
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
            logger?.LogWarning("SQL Server connection string is empty; skipping Merchello migrations.");
            return;
        }

        // Create a DbContext with the correct MigrationsAssembly setting
        var optionsBuilder = new DbContextOptionsBuilder<MerchelloDbContext>();
        optionsBuilder.UseSqlServer(
            connectionString,
            x => x.MigrationsAssembly(GetType().Assembly.FullName));

        await using var context = new MerchelloDbContext(optionsBuilder.Options);
        var pendingMigrations = (await context.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
        if (pendingMigrations.Count == 0)
        {
            logger?.LogDebug("No pending Merchello SQL Server migrations to apply.");
            return;
        }

        using var migrationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        migrationCts.CancelAfter(DefaultMigrationTimeout);

        try
        {
            await context.Database.MigrateAsync(migrationCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Merchello SQL Server database migration timed out after {DefaultMigrationTimeout.TotalSeconds:F0} seconds.");
        }
    }

    private string? ResolveConnectionString()
    {
        var raw = connectionStrings.CurrentValue.ConnectionString;
        return string.IsNullOrWhiteSpace(raw) ? raw : MerchelloDbContext.ResolveDataDirectory(raw);
    }
}
