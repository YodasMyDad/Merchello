using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Globalization;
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
/// Handles executing EF Core migrations for SQLite databases, including recovery from abandoned
/// EF Core <c>__EFMigrationsLock</c> rows left behind by crashed or terminated processes.
/// </summary>
public class SqliteMigrationProvider : IMerchelloMigrationProvider
{
    internal const string MigrationsLockTableName = "__EFMigrationsLock";

    private static readonly TimeSpan DefaultStaleLockAge = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DefaultRecentLockGracePeriod = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultLockPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DefaultMigrationTimeout = TimeSpan.FromMinutes(5);

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ProcessMigrationLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly IOptionsMonitor<ConnectionStrings> _connectionStrings;
    private readonly ILogger<SqliteMigrationProvider> _logger;
    private readonly TimeSpan _staleLockAge;
    private readonly TimeSpan _recentLockGracePeriod;
    private readonly TimeSpan _lockPollInterval;
    private readonly TimeSpan _migrationTimeout;

    public SqliteMigrationProvider(
        IOptionsMonitor<ConnectionStrings> connectionStrings,
        ILogger<SqliteMigrationProvider> logger)
        : this(
            connectionStrings,
            logger,
            DefaultStaleLockAge,
            DefaultRecentLockGracePeriod,
            DefaultLockPollInterval,
            DefaultMigrationTimeout)
    {
    }

    internal SqliteMigrationProvider(
        IOptionsMonitor<ConnectionStrings> connectionStrings,
        ILogger<SqliteMigrationProvider> logger,
        TimeSpan staleLockAge,
        TimeSpan recentLockGracePeriod,
        TimeSpan lockPollInterval,
        TimeSpan migrationTimeout)
    {
        _connectionStrings = connectionStrings;
        _logger = logger;
        _staleLockAge = staleLockAge > TimeSpan.Zero ? staleLockAge : DefaultStaleLockAge;
        _recentLockGracePeriod = recentLockGracePeriod >= TimeSpan.Zero ? recentLockGracePeriod : DefaultRecentLockGracePeriod;
        _lockPollInterval = lockPollInterval > TimeSpan.Zero ? lockPollInterval : DefaultLockPollInterval;
        _migrationTimeout = migrationTimeout > TimeSpan.Zero ? migrationTimeout : DefaultMigrationTimeout;
    }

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
            _logger.LogWarning("SQLite connection string is empty; skipping Merchello migrations.");
            return;
        }

        // Create a DbContext with the correct MigrationsAssembly setting
        var optionsBuilder = new DbContextOptionsBuilder<MerchelloDbContext>();
        optionsBuilder.UseSqlite(
            connectionString,
            x => x.MigrationsAssembly(GetType().Assembly.FullName));

        await using var context = new MerchelloDbContext(optionsBuilder.Options);
        var processLockKey = ResolveProcessLockKey(context, connectionString);
        var processLock = ProcessMigrationLocks.GetOrAdd(processLockKey, static _ => new SemaphoreSlim(1, 1));

        await processLock.WaitAsync(cancellationToken);
        try
        {
            await ClearAbandonedMigrationLockIfPresentAsync(context, cancellationToken);

            var pendingMigrations = (await context.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
            if (pendingMigrations.Count > 0)
            {
                using var migrationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                migrationCts.CancelAfter(_migrationTimeout);

                try
                {
                    await context.Database.MigrateAsync(migrationCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"Merchello SQLite database migration timed out after {_migrationTimeout.TotalSeconds:F0} seconds.");
                }
            }
            else
            {
                _logger.LogDebug("No pending Merchello SQLite migrations to apply.");
            }

            await ApplySqliteConcurrencyPragmasAsync(context, cancellationToken);
        }
        finally
        {
            processLock.Release();
        }
    }

    private string? ResolveConnectionString()
    {
        var raw = _connectionStrings.CurrentValue.ConnectionString;
        return string.IsNullOrWhiteSpace(raw) ? raw : MerchelloDbContext.ResolveDataDirectory(raw);
    }

    private static string ResolveProcessLockKey(MerchelloDbContext context, string connectionString)
    {
        var dataSource = context.Database.GetDbConnection().DataSource;
        return !string.IsNullOrWhiteSpace(dataSource) &&
               !dataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
            ? dataSource
            : connectionString;
    }

    /// <summary>
    /// EF Core's SQLite migration lock (<c>__EFMigrationsLock</c>) is a physical table row rather than a
    /// session-scoped lock. If a process crashes or is forcefully terminated mid-migration, the row remains
    /// forever and causes EF Core's <c>AcquireDatabaseLockAsync</c> to loop indefinitely without logging.
    /// This check clears immediately stale rows (older than <see cref="_staleLockAge"/> or unparseable) and
    /// gives recent rows a short grace period before conditionally clearing them if untouched.
    /// </summary>
    private async Task ClearAbandonedMigrationLockIfPresentAsync(
        MerchelloDbContext context,
        CancellationToken cancellationToken)
    {
        var connection = context.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await context.Database.OpenConnectionAsync(cancellationToken);
        }

        try
        {
            if (!await LockTableExistsAsync(connection, cancellationToken))
            {
                return;
            }

            var lockRows = await ReadMigrationLockRowsAsync(connection, cancellationToken);
            if (lockRows.Count == 0)
            {
                return;
            }

            _logger.LogWarning(
                "Detected existing EF Core SQLite migration lock row(s) in {TableName} (Count={Count}, Timestamp={Timestamp}).",
                MigrationsLockTableName,
                lockRows.Count,
                lockRows[0].Timestamp ?? "(null)");

            var remainingRecent = new List<(long Id, string? Timestamp)>();
            var nowUtc = DateTimeOffset.UtcNow;

            foreach (var row in lockRows)
            {
                if (IsImmediatelyStale(row.Timestamp, nowUtc, out var age))
                {
                    var deleted = await DeleteLockRowAsync(connection, row.Id, row.Timestamp, cancellationToken);
                    if (deleted > 0)
                    {
                        _logger.LogWarning(
                            "Cleared stale EF Core SQLite migration lock row (Id={LockId}, Timestamp={Timestamp}, Age={Age}) from {TableName}.",
                            row.Id,
                            row.Timestamp ?? "(null)",
                            age?.ToString() ?? "unparseable",
                            MigrationsLockTableName);
                    }
                }
                else
                {
                    remainingRecent.Add(row);
                }
            }

            if (remainingRecent.Count == 0)
            {
                return;
            }

            // A recent lock may belong to either an active migrator or a process killed moments ago.
            // Wait briefly for an active migrator to release it; if unchanged after the grace period,
            // conditionally clear it (SQLite's file-level write lock still serializes active DDL transactions).
            var initialSnapshot = remainingRecent.ToDictionary(r => r.Id, r => r.Timestamp);
            var waited = TimeSpan.Zero;
            var graceDeadlineUtc = DateTimeOffset.UtcNow.Add(_recentLockGracePeriod);
            var hardDeadlineUtc = DateTimeOffset.UtcNow.Add(_recentLockGracePeriod + _recentLockGracePeriod);

            while (DateTimeOffset.UtcNow < graceDeadlineUtc && DateTimeOffset.UtcNow < hardDeadlineUtc)
            {
                var remainingWait = graceDeadlineUtc - DateTimeOffset.UtcNow;
                var delay = remainingWait < _lockPollInterval ? remainingWait : _lockPollInterval;
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken);
                    waited += delay;
                }

                var currentRows = await ReadMigrationLockRowsAsync(connection, cancellationToken);
                if (currentRows.Count == 0)
                {
                    _logger.LogInformation(
                        "Existing EF Core SQLite migration lock in {TableName} was released after {WaitMs}ms; continuing migrations.",
                        MigrationsLockTableName,
                        (int)waited.TotalMilliseconds);
                    return;
                }

                // If another active process replaced the lock row with a newer timestamp, extend once up to hardDeadlineUtc.
                var changed = false;
                foreach (var current in currentRows)
                {
                    if (!initialSnapshot.TryGetValue(current.Id, out var seenTs) ||
                        !string.Equals(seenTs, current.Timestamp, StringComparison.Ordinal))
                    {
                        initialSnapshot[current.Id] = current.Timestamp;
                        changed = true;
                    }
                }

                if (changed)
                {
                    graceDeadlineUtc = DateTimeOffset.UtcNow.Add(_recentLockGracePeriod);
                }

                remainingRecent = currentRows;
            }

            foreach (var row in remainingRecent)
            {
                var deleted = await DeleteLockRowAsync(connection, row.Id, row.Timestamp, cancellationToken);
                if (deleted > 0)
                {
                    _logger.LogWarning(
                        "Cleared abandoned EF Core SQLite migration lock row (Id={LockId}, Timestamp={Timestamp}) from {TableName} after waiting {WaitSeconds:F1}s.",
                        row.Id,
                        row.Timestamp ?? "(null)",
                        MigrationsLockTableName,
                        waited.TotalSeconds);
                }
            }
        }
        finally
        {
            if (shouldClose)
            {
                await context.Database.CloseConnectionAsync();
            }
        }
    }

    private bool IsImmediatelyStale(string? rawTimestamp, DateTimeOffset nowUtc, out TimeSpan? age)
    {
        if (string.IsNullOrWhiteSpace(rawTimestamp) ||
            !DateTimeOffset.TryParse(
                rawTimestamp,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsedUtc))
        {
            age = null;
            return true;
        }

        age = nowUtc - parsedUtc;
        return age >= _staleLockAge;
    }

    private static async Task<bool> LockTableExistsAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        await using var checkCommand = connection.CreateCommand();
        checkCommand.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;";
        var nameParam = checkCommand.CreateParameter();
        nameParam.ParameterName = "$name";
        nameParam.Value = MigrationsLockTableName;
        checkCommand.Parameters.Add(nameParam);

        var exists = await checkCommand.ExecuteScalarAsync(cancellationToken);
        return exists is not null and not DBNull;
    }

    private static async Task<List<(long Id, string? Timestamp)>> ReadMigrationLockRowsAsync(
        DbConnection connection,
        CancellationToken cancellationToken)
    {
        var rows = new List<(long Id, string? Timestamp)>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT \"Id\", \"Timestamp\" FROM \"{MigrationsLockTableName}\";";

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetInt64(0);
            var timestamp = reader.IsDBNull(1) ? null : reader.GetString(1);
            rows.Add((id, timestamp));
        }

        return rows;
    }

    private static async Task<int> DeleteLockRowAsync(
        DbConnection connection,
        long id,
        string? timestamp,
        CancellationToken cancellationToken)
    {
        await using var deleteCommand = connection.CreateCommand();
        var idParam = deleteCommand.CreateParameter();
        idParam.ParameterName = "$id";
        idParam.Value = id;
        deleteCommand.Parameters.Add(idParam);

        if (timestamp is null)
        {
            deleteCommand.CommandText =
                $"DELETE FROM \"{MigrationsLockTableName}\" WHERE \"Id\" = $id AND \"Timestamp\" IS NULL;";
        }
        else
        {
            deleteCommand.CommandText =
                $"DELETE FROM \"{MigrationsLockTableName}\" WHERE \"Id\" = $id AND \"Timestamp\" = $ts;";
            var tsParam = deleteCommand.CreateParameter();
            tsParam.ParameterName = "$ts";
            tsParam.Value = timestamp;
            deleteCommand.Parameters.Add(tsParam);
        }

        return await deleteCommand.ExecuteNonQueryAsync(cancellationToken);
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
            _logger.LogWarning(ex, "Unable to enable SQLite WAL mode. Continuing with existing journal mode.");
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
            _logger.LogWarning(
                ex,
                "Unable to seed Merchello SQLite write lock row ({LockId}) in umbracoLock. Runtime self-heal will retry on first write.",
                MerchelloSqliteLocks.WriteLockId);
        }
    }
}
