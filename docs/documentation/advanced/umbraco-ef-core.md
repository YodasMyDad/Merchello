---
description: Essential Umbraco EFCoreScope rules for Merchello, covering avoiding Task.WhenAll, nested transactions, and long-lived scopes, gating background jobs, READ_COMMITTED_SNAPSHOT on SQL Server, SQLite projection limits, and JsonElement unwrapping.
---

# Umbraco EF Core Integration Notes

Merchello accesses the database through EF Core (EF Core 10 on `2.x`/`3.x` `.NET 10`; EF Core 11 on `4.x` `.NET 11`) and Umbraco's `EFCoreScope` (`IEFCoreScopeProvider<MerchelloDbContext>`). Umbraco 18 renamed the scope interface from `IEfCoreScope<T>` (Umbraco 17) to `IEFCoreScope<T>` (retained in Umbraco 19). All three release branches (`v17/main`, `v18/main`, `v19/main`) share identical tri-branch migration IDs generated on `v17/main`. Follow these core rules whenever code touches the database:

1. **Never parallelize DB calls with `Task.WhenAll`.**
2. **Use `ExecuteWriteWithContextAsync` for mutations (`MERCH041`); never start manual transactions, await after `scope.Complete()`, or reuse an open `EFCoreScope` across I/O.**
3. **Always gate background jobs with `HostedServiceRuntimeGate`.**

## Rule 1: No `Task.WhenAll` with Database Calls

`EFCoreScope` tracks ambient scope via `AsyncLocal`. Concurrent DB calls corrupt ambient scope disposal (`The Scope being disposed is not the Ambient Scope`) or trigger MARS errors (`The connection does not support MultipleActiveResultSets`). Always `await` sequentially across controllers, services, strategies, and notification handlers.

## Rule 2: `EFCoreScope` Lifecycle, SQLite Write Promotion & No Nested Transactions

`EFCoreScope` already owns an ambient transaction. Calling `db.Database.BeginTransactionAsync()` inside `ExecuteWithContextAsync()` or `ExecuteWriteWithContextAsync()` throws `InvalidOperationException`. Never `await` after `scope.Complete()`, and never hold one `EFCoreScope` open across HTTP/disk I/O or nested service scopes and call `Execute[Write]WithContextAsync` a second time (causes 30s SQLite locks — use separate short read/write scopes).

For **every mutating `EFCoreScope`**, use **`scope.ExecuteWriteWithContextAsync(...)`** from `Merchello.Core.Data.Extensions` (enforced by Roslyn analyzer `MERCH041`):

```csharp
using Merchello.Core.Data.Extensions;

using var scope = scopeProvider.CreateScope();
await scope.ExecuteWriteWithContextAsync(async db =>
{
    db.MyEntities.Add(entity);
    await db.SaveChangesAsync(ct);
    return true;
});
scope.Complete(); // Commits; omitting Complete() rolls back on disposal
```

- **Why `ExecuteWriteWithContextAsync` matters on SQLite:** Umbraco keeps `SqliteAddPreferDeferredInterceptor` (`BEGIN DEFERRED`) so concurrent WAL readers never block each other. `ExecuteWriteWithContextAsync` promotes a mutating SQLite transaction to a `RESERVED` write lock *before* its first `SELECT` by updating Umbraco's `umbracoLock` row `-9001` (`MerchelloSqliteLocks.WriteLockId`, seeded in `SqliteMigrationProvider` with runtime self-heal), preventing 30-second `SQLITE_BUSY_SNAPSHOT` timeouts while adding **zero extra SQL on SQL Server**.
- **Do not add a `PRAGMA busy_timeout` interceptor** or depend on `Umbraco.Cms.Persistence.Sqlite` in `Merchello.Core.Sqlite` — Merchello matches Umbraco's `CommandTimeout`-driven SQLite model and avoids pulling `SqliteComposer` into SQL Server hosts.

Add `.AsNoTracking()` for read-only queries (`ExecuteWithContextAsync`); use `.AsSplitQuery()` for multiple collection `Include()`s; rely on unique constraints + catching `DbUpdateException` for concurrency.

## Rule 3: Background Jobs (`HostedServiceRuntimeGate`)

Merchello registers **32 `BackgroundService` workers** in `MerchelloBuilderExtensions.BackgroundJobs.cs`. Singleton workers must isolate `AsyncLocal`, wait for `RuntimeLevel.Run` on a scheduling node, skip DB work while `ISeedDataInstallationState.IsInstalling`, retry transient SQLite locks, and create a fresh DI scope per cycle (iterating stores via `IStoreContext.BeginScope(...)` when store-scoped):

| Method | Behavior |
| --- | --- |
| `RunIsolatedAsync(run, ct)` | Suppresses `ExecutionContext` flow around `Task.Run(...)` so HTTP `AsyncLocal` state never leaks into background workers. |
| `WaitForSchedulingNodeAsync(...)` / `WaitForRunLevelAsync(...)` | Polls `IRuntimeState.Level` until `RuntimeLevel.Run` and restricts clustered DB ticks to `ServerRole.Single` / `SchedulingPublisher`. |
| `ExecuteWithSqliteLockRetryAsync(op, logger, name, ct, maxAttempts = 4)` | Retries transient SQLite lock errors (codes `5`, `6`, and `262` [`SQLITE_BUSY_SNAPSHOT`], `"database is locked"`, and `"database table is locked"`) with linear backoff `min(1200ms, 200ms * attempt)`; passthrough on SQL Server. |
| `IsTransientSqliteLockException(ex)` | Recursively detects transient SQLite lock exceptions (including `DbUpdateException` inner `SqliteException`). |

```csharp
public class MyBackgroundJob(
    IServiceScopeFactory scopeFactory,
    IRuntimeState runtimeState,
    IServerRoleAccessor serverRoleAccessor,
    ILogger<MyBackgroundJob> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken ct)
        => HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, ct);

    private async Task ExecuteCoreAsync(CancellationToken ct)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState, serverRoleAccessor, logger, nameof(MyBackgroundJob), ct))
            return;

        await Task.Delay(TimeSpan.FromSeconds(30), ct);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (!ct.IsCancellationRequested)
        {
            if (HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(MyBackgroundJob)))
            {
                await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
                {
                    using var scope = scopeFactory.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<IMyService>().DoSomethingAsync(ct);
                    return true;
                }, logger, nameof(MyBackgroundJob), ct);
            }
            if (!await timer.WaitForNextTickAsync(ct)) break;
        }
    }
}
```

## Use SQL Server for a Live Shop { #sql-server-for-a-live-shop }

SQLite is fine for development, tests and demos. Use SQL Server for a live shop. On SQLite, a sign-in, a new account or a content save can hang for several minutes when several people are busy at once. The cause is in Umbraco, also without Merchello ([issue #24383](https://github.com/umbraco/Umbraco-CMS/issues/24383)). Umbraco lists the fix for 17.10, 18.5 and 19.1. Saving Backoffice users and user groups can still hang in later versions ([issue #25200](https://github.com/umbraco/Umbraco-CMS/issues/25200)).

## SQL Server: Turn On `READ_COMMITTED_SNAPSHOT` { #read-committed-snapshot }

We recommend this database setting for every shop on SQL Server. Without it, a request that reads an order waits while another request saves that order, and two such requests can end up waiting for each other. SQL Server then stops one of them with error `1205` (deadlock). With the setting on, a read gets the last saved version of a row and doesn't wait.

**Merchello never changes this setting.** It belongs to your database, which Umbraco and your own code use as well. Merchello also works without it: its own payment, order and stock changes lock the rows they need, whether the setting is on or off.

Azure SQL Database has it on by default. SQL Server and Azure SQL Managed Instance have it off by default. To check the current database:

```sql
SELECT name, is_read_committed_snapshot_on
FROM sys.databases
WHERE name = DB_NAME();
```

To turn it on:

1. Back up the database and try the change on a staging copy first.
2. Choose a quiet moment and stop the website on every server. SQL Server makes the change only when no other connection to the database is open; otherwise the command waits.
3. Run this with your own database name, from a login that may alter the database:

    ```sql
    ALTER DATABASE [YourDatabase] SET READ_COMMITTED_SNAPSHOT ON;
    ```

4. Run the check above again, then start the website.

If the command keeps waiting, another connection is still open, for example a query window or a scheduled job. Close it. Adding `WITH ROLLBACK IMMEDIATE` to the command disconnects everyone and undoes what they had not saved yet, so don't use that while the shop is taking orders.

What it costs:

- **Space in `tempdb`:** SQL Server keeps the older row versions there (or in the database itself when accelerated database recovery is on). Long transactions keep versions for longer. If `tempdb` runs full, reads that need an old version can fail, so watch its size.
- **Up to 14 bytes per row**, added when a row is inserted or next changed. This can split index pages.
- **Some extra processor and disk work** for keeping and reading versions.
- **Other code on the same database** also reads the last saved version instead of waiting. Code that reads a value, decides, and then writes must lock the row itself, for example with `UPDLOCK`.

It doesn't remove every wait: two requests that change the same row still wait for each other, and can still deadlock. To go back, run the same command with `OFF`, again with no other connections open.

Microsoft's reference: [ALTER DATABASE SET options](https://learn.microsoft.com/en-us/sql/t-sql/statements/alter-database-transact-sql-set-options) and the [locking and row versioning guide](https://learn.microsoft.com/en-us/sql/relational-databases/sql-server-transaction-locking-and-row-versioning-guide).

## SQLite, `.NET 11` Runtime-Async, Startup & Migration Pitfalls { #sqlite-serialization-pitfalls }

- **No `Min()`/`Max()` in EF `Select` projections:** SQLite throws `no such function: ef_min`. Project placeholders, load minimal columns separately, aggregate in memory, and patch DTOs (see `ProductService.QueryProductsSummary()`).
- **Avoid SQL decimal comparisons on SQLite:** SQLite's `ef_compare` function fails when wrapped by MiniProfiler's `ProfiledDbConnection`. Load minimal columns and compare/filter `decimal` values in memory.
- **`JsonElement` unwrapping:** `Dictionary<string, object>` values (e.g. `ExtendedData`) deserialize as `System.Text.Json.JsonElement`. Always call `.UnwrapJsonElement()` before `Convert.*` or `.ToString()` (`Convert.ToDecimal(extendedData["Price"].UnwrapJsonElement())`).
- **First-boot pool protection (`ResilientMerchelloDbContextFactory`):** Wraps Umbraco's pooled `IDbContextFactory<MerchelloDbContext>` so interactive first-boot installs starting in `RuntimeLevel.Install` (before a connection string is written to `appsettings.json`) never poison `DbContextPool<MerchelloDbContext>` with an unconfigured context; once Umbraco transitions to `RuntimeLevel.Run`, a configured `PooledDbContextFactory<MerchelloDbContext>` is lazily created and reused.
- **Dual-provider migrations & abandoned lock recovery:** `MerchelloDbContext` auto-detects Umbraco's DB provider. `RunMerchMigration` handles **both** `UmbracoApplicationStartingNotification` (primary cold-boot run before Kestrel accepts requests) and `UmbracoApplicationStartedNotification` (retry-only if startup deferred), guarded by `IMerchelloStartupState`. On SQLite, `SqliteMigrationProvider` enables `PRAGMA journal_mode=WAL;`, seeds `umbracoLock` row `-9001`, and automatically clears stale/abandoned `__EFMigrationsLock` rows left behind by crashed processes.
- **Tri-branch migration parity:** Always scaffold new migrations **once on `v17/main`** for both `Merchello.Core.Sqlite` and `Merchello.Core.SqlServer` via `.\scripts\add-migration.ps1`, then merge/cherry-pick the exact same migration IDs to `v18/main` and `v19/main`. **Never** scaffold EF Core migrations on `v18/main` or `v19/main` — EF Core 11 model snapshots are incompatible with EF Core 10.
- **`.NET 11` runtime-async (`v19/main`):** Merchello `4.x` compiles with `<Features>$(Features);runtime-async=on</Features>` matching Umbraco 19. Perform a clean rebuild whenever `<Features>` changes, and ensure any `ExecutionContext.SuppressFlow()` block wraps `Task.Run(...)` or a `Timer` rather than calling an `async` method directly (enforced by `MERCH037` and verified by `HostedServiceRuntimeGateTests`).

**Key files:** `src/Merchello.Core/Data/Context/MerchelloDbContext.cs`, `src/Merchello.Core/Data/Context/ResilientMerchelloDbContextFactory.cs`, `src/Merchello.Core/Data/Extensions/MerchelloEfCoreScopeExtensions.cs`, `src/Merchello.Core/Data/Handlers/RunMerchMigration.cs`, `src/Merchello.Core.Sqlite/SqliteMigrationProvider.cs`, `src/Merchello.Core/Shared/Services/HostedServiceRuntimeGate.cs`, `src/Merchello.Core/Shared/Extensions/JsonElementExtensions.cs`, `scripts/add-migration.ps1`, [docs/internal/ef-core-and-migrations.md](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/ef-core-and-migrations.md).

## Related Guides

- [Entity Relationships](entity-relationships.md) | [Background Jobs](../background-jobs/background-jobs.md)
- [Notification System](../notifications/notification-system.md) | [Custom Order Grouping](../extending/custom-order-grouping.md)
