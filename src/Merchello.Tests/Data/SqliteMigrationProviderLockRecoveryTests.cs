using Merchello.Core.Data;
using Merchello.Core.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Configuration.Models;
using Xunit;

namespace Merchello.Tests.Data;

public class SqliteMigrationProviderLockRecoveryTests : IDisposable
{
    private readonly string _tempDir;

    public SqliteMigrationProviderLockRecoveryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"merchello-lock-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp file cleanup on Windows
        }
    }

    [Fact]
    public async Task MigrateAsync_WhenStaleEfMigrationsLockRowExists_ClearsLockAndCompletesMigrations()
    {
        var dbPath = Path.Combine(_tempDir, "stale-lock.sqlite");
        var connectionString = $"Data Source={dbPath}";

        // Seed an old leftover __EFMigrationsLock row as if a previous process crashed mid-migration.
        var staleTimestamp = DateTimeOffset.UtcNow.AddMinutes(-15).ToString("yyyy-MM-dd HH:mm:ss.fffffff+00:00");
        await SeedMigrationLockRowAsync(connectionString, staleTimestamp);

        var provider = CreateProvider(
            connectionString,
            staleLockAge: TimeSpan.FromMinutes(2),
            recentLockGracePeriod: TimeSpan.FromMilliseconds(200),
            lockPollInterval: TimeSpan.FromMilliseconds(25));

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await provider.MigrateAsync(timeoutCts.Token);

        var applied = await provider.GetAppliedMigrationsAsync(timeoutCts.Token);
        applied.ShouldNotBeEmpty();
        (await CountMigrationLockRowsAsync(connectionString)).ShouldBe(0);
    }

    [Fact]
    public async Task MigrateAsync_WhenRecentAbandonedEfMigrationsLockRowExists_WaitsGracePeriodThenClearsAndMigrates()
    {
        var dbPath = Path.Combine(_tempDir, "recent-abandoned-lock.sqlite");
        var connectionString = $"Data Source={dbPath}";

        // Simulate a process killed moments before restart (fresh timestamp, no active writer).
        var recentTimestamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fffffff+00:00");
        await SeedMigrationLockRowAsync(connectionString, recentTimestamp);

        var provider = CreateProvider(
            connectionString,
            staleLockAge: TimeSpan.FromMinutes(2),
            recentLockGracePeriod: TimeSpan.FromMilliseconds(150),
            lockPollInterval: TimeSpan.FromMilliseconds(25));

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await provider.MigrateAsync(timeoutCts.Token);

        var applied = await provider.GetAppliedMigrationsAsync(timeoutCts.Token);
        applied.ShouldNotBeEmpty();
        (await CountMigrationLockRowsAsync(connectionString)).ShouldBe(0);
    }

    [Fact]
    public async Task MigrateAsync_WhenUnparseableEfMigrationsLockRowExists_ClearsLockAndMigrates()
    {
        var dbPath = Path.Combine(_tempDir, "corrupt-lock.sqlite");
        var connectionString = $"Data Source={dbPath}";

        await SeedMigrationLockRowAsync(connectionString, "not-a-valid-timestamp");

        var provider = CreateProvider(
            connectionString,
            staleLockAge: TimeSpan.FromMinutes(2),
            recentLockGracePeriod: TimeSpan.FromMilliseconds(150),
            lockPollInterval: TimeSpan.FromMilliseconds(25));

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await provider.MigrateAsync(timeoutCts.Token);

        var applied = await provider.GetAppliedMigrationsAsync(timeoutCts.Token);
        applied.ShouldNotBeEmpty();
        (await CountMigrationLockRowsAsync(connectionString)).ShouldBe(0);
    }

    [Fact]
    public async Task MigrateAsync_WhenAlreadyMigratedAndStaleLockRowExists_ClearsLockWithoutHanging()
    {
        var dbPath = Path.Combine(_tempDir, "already-migrated-lock.sqlite");
        var connectionString = $"Data Source={dbPath}";

        var provider = CreateProvider(
            connectionString,
            staleLockAge: TimeSpan.FromMinutes(2),
            recentLockGracePeriod: TimeSpan.FromMilliseconds(150),
            lockPollInterval: TimeSpan.FromMilliseconds(25));

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await provider.MigrateAsync(timeoutCts.Token);

        // Leave an abandoned lock row behind on an already-migrated database.
        var staleTimestamp = DateTimeOffset.UtcNow.AddMinutes(-10).ToString("yyyy-MM-dd HH:mm:ss.fffffff+00:00");
        await SeedMigrationLockRowAsync(connectionString, staleTimestamp);

        await provider.MigrateAsync(timeoutCts.Token);
        (await CountMigrationLockRowsAsync(connectionString)).ShouldBe(0);
    }

    [Fact]
    public async Task MigrateAsync_WhenAnotherProcessReleasesRecentLockDuringGracePeriod_CompletesCleanly()
    {
        var dbPath = Path.Combine(_tempDir, "released-lock.sqlite");
        var connectionString = $"Data Source={dbPath}";

        var recentTimestamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fffffff+00:00");
        await SeedMigrationLockRowAsync(connectionString, recentTimestamp);

        var provider = CreateProvider(
            connectionString,
            staleLockAge: TimeSpan.FromMinutes(2),
            recentLockGracePeriod: TimeSpan.FromSeconds(3),
            lockPollInterval: TimeSpan.FromMilliseconds(30));

        var releaseTask = Task.Run(async () =>
        {
            await Task.Delay(120);
            await ClearMigrationLockRowsAsync(connectionString);
        });

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await provider.MigrateAsync(timeoutCts.Token);
        await releaseTask;

        var applied = await provider.GetAppliedMigrationsAsync(timeoutCts.Token);
        applied.ShouldNotBeEmpty();
        (await CountMigrationLockRowsAsync(connectionString)).ShouldBe(0);
    }

    [Fact]
    public async Task MigrateAsync_WhileAnotherProcessStillMigrates_LeavesItsLockAlone()
    {
        var connectionString = $"Data Source={Path.Combine(_tempDir, "live-lock.sqlite")}";
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fffffff+00:00");
        await SeedMigrationLockRowAsync(connectionString, timestamp);
        var provider = CreateProvider(
            connectionString,
            staleLockAge: TimeSpan.FromMinutes(2),
            recentLockGracePeriod: TimeSpan.FromSeconds(3),
            lockPollInterval: TimeSpan.FromMilliseconds(25));
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        // One transaction for each migration, with a short pause in between: longer than the grace period altogether.
        var second = Task.Run(() => provider.MigrateAsync(timeoutCts.Token));
        await WriteInTransactionsAsync(connectionString, TimeSpan.FromSeconds(1), () => Task.FromResult(false), count: 5);

        // Not only a row: the second process adds its own after it clears this one.
        (await ReadMigrationLockTimestampAsync(connectionString)).ShouldBe(timestamp);

        await ClearMigrationLockRowsAsync(connectionString);
        await second;
        (await provider.GetAppliedMigrationsAsync(timeoutCts.Token)).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task MigrateAsync_WhenAnAbandonedLockIsOnABusyDatabase_StillClearsIt()
    {
        var connectionString = $"Data Source={Path.Combine(_tempDir, "busy-database.sqlite")}";
        await SeedMigrationLockRowAsync(connectionString, DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fffffff+00:00"));
        var provider = CreateProvider(
            connectionString,
            staleLockAge: TimeSpan.FromSeconds(3),
            recentLockGracePeriod: TimeSpan.FromSeconds(1),
            lockPollInterval: TimeSpan.FromMilliseconds(25));
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var migration = Task.Run(() => provider.MigrateAsync(timeoutCts.Token));
        await WriteInTransactionsAsync(
            connectionString,
            TimeSpan.FromMilliseconds(100),
            async () => migration.IsCompleted || await CountMigrationLockRowsAsync(connectionString) == 0,
            count: int.MaxValue);

        await migration;
        (await provider.GetAppliedMigrationsAsync(timeoutCts.Token)).ShouldNotBeEmpty();
    }

    private static async Task WriteInTransactionsAsync(string connectionString, TimeSpan duration, Func<Task<bool>> isDone, int count)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        for (var i = 0; i < count && !await isDone(); i++)
        {
            await using (var transaction = connection.BeginTransaction())
            {
                await Task.Delay(duration);
                await transaction.CommitAsync();
            }

            await Task.Delay(200);
        }
    }

    private static SqliteMigrationProvider CreateProvider(
        string connectionString,
        TimeSpan staleLockAge,
        TimeSpan recentLockGracePeriod,
        TimeSpan lockPollInterval)
    {
        var connectionStrings = new Mock<IOptionsMonitor<ConnectionStrings>>();
        connectionStrings.SetupGet(x => x.CurrentValue).Returns(new ConnectionStrings
        {
            ConnectionString = connectionString,
            ProviderName = "Microsoft.Data.Sqlite"
        });

        return new SqliteMigrationProvider(
            connectionStrings.Object,
            new Mock<ILogger<SqliteMigrationProvider>>().Object,
            staleLockAge,
            recentLockGracePeriod,
            lockPollInterval,
            TimeSpan.FromSeconds(30));
    }

    private static async Task SeedMigrationLockRowAsync(string connectionString, string timestamp)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS "{SqliteMigrationProvider.MigrationsLockTableName}" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK___EFMigrationsLock" PRIMARY KEY,
                "Timestamp" TEXT NOT NULL
            );
            INSERT OR REPLACE INTO "{SqliteMigrationProvider.MigrationsLockTableName}" ("Id", "Timestamp")
            VALUES (1, $ts);
            """;
        cmd.Parameters.AddWithValue("$ts", timestamp);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task ClearMigrationLockRowsAsync(string connectionString)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"DELETE FROM \"{SqliteMigrationProvider.MigrationsLockTableName}\";";
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string?> ReadMigrationLockTimestampAsync(string connectionString)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT \"Timestamp\" FROM \"{SqliteMigrationProvider.MigrationsLockTableName}\";";
        return await cmd.ExecuteScalarAsync() as string;
    }

    private static async Task<long> CountMigrationLockRowsAsync(string connectionString)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM \"{SqliteMigrationProvider.MigrationsLockTableName}\";";
        var result = await cmd.ExecuteScalarAsync();
        return result is long count ? count : Convert.ToInt64(result);
    }
}
