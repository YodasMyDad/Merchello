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
    public string ProviderName => "Microsoft.Data.SqlClient";

    public async Task<IReadOnlyList<string>> GetAppliedMigrationsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var connectionString = ResolveConnectionString();
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                return [];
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
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "Could not inspect applied SQL Server Merchello migrations before migrating.");
            return [];
        }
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
        await context.Database.MigrateAsync(cancellationToken);
    }

    private string? ResolveConnectionString()
    {
        var raw = connectionStrings.CurrentValue.ConnectionString;
        return string.IsNullOrWhiteSpace(raw) ? raw : MerchelloDbContext.ResolveDataDirectory(raw);
    }
}
