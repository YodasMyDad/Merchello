using System.Runtime.CompilerServices;
using Merchello.Core.Data;
using Merchello.Core.Data.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;

[assembly: InternalsVisibleTo("Merchello.Tests")]

namespace Merchello.Core.SqlServer;

/// <summary>
/// SQL Server implementation of IMerchelloMigrationProvider.
/// Handles executing EF Core migrations for SQL Server databases.
/// </summary>
public class SqlServerMigrationProvider : IMerchelloMigrationProvider
{
    private static readonly TimeSpan DefaultMigrationTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Migrations that write every row of a table that grows with each order. When one is stopped, all its work is undone and
    /// the next start begins again, so with the ordinary limit a very large shop would never start.
    /// </summary>
    private static readonly string[] LongMigrations = ["WidenTaxRates"];

    internal static readonly TimeSpan LongMigrationTimeout = TimeSpan.FromHours(1);

    private readonly IOptionsMonitor<ConnectionStrings> _connectionStrings;
    private readonly ILogger<SqlServerMigrationProvider>? _logger;
    private readonly TimeSpan _migrationTimeout;

    public SqlServerMigrationProvider(
        IOptionsMonitor<ConnectionStrings> connectionStrings,
        ILogger<SqlServerMigrationProvider>? logger = null)
        : this(connectionStrings, logger, DefaultMigrationTimeout)
    {
    }

    internal SqlServerMigrationProvider(
        IOptionsMonitor<ConnectionStrings> connectionStrings,
        ILogger<SqlServerMigrationProvider>? logger,
        TimeSpan migrationTimeout)
    {
        _connectionStrings = connectionStrings;
        _logger = logger;
        _migrationTimeout = migrationTimeout > TimeSpan.Zero ? migrationTimeout : DefaultMigrationTimeout;
    }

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
            _logger?.LogWarning("SQL Server connection string is empty; skipping Merchello migrations.");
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
            _logger?.LogDebug("No pending Merchello SQL Server migrations to apply.");
            return;
        }

        var timeout = _migrationTimeout;
        if (timeout < LongMigrationTimeout &&
            pendingMigrations.Any(m => LongMigrations.Any(name => m.EndsWith($"_{name}", StringComparison.Ordinal))))
        {
            timeout = LongMigrationTimeout;
            _logger?.LogInformation(
                "This update of the Merchello tables writes every order line again. Do not stop the site before it is done.");
        }

        using var migrationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        migrationCts.CancelAfter(timeout);

        // SQL Server stops a command after 30 seconds by default. A step that changes a large table can take longer, and a
        // second server waits inside a command while the first one migrates. This context is only used here, so the time
        // limit of ordinary queries does not change.
        context.Database.SetCommandTimeout(timeout);

        try
        {
            await context.Database.MigrateAsync(migrationCts.Token);
        }
        catch (Exception ex) when (migrationCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // SqlClient reports a cancelled command as a SqlException.
            throw new TimeoutException(
                $"Merchello SQL Server database migration timed out after {timeout.TotalSeconds:F0} seconds.",
                ex);
        }
    }

    private string? ResolveConnectionString()
    {
        var raw = _connectionStrings.CurrentValue.ConnectionString;
        return string.IsNullOrWhiteSpace(raw) ? raw : MerchelloDbContext.ResolveDataDirectory(raw);
    }
}
