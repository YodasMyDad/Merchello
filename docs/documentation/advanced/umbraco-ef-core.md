---
description: Essential Umbraco EFCoreScope rules for Merchello, covering avoiding Task.WhenAll, nested transactions, and long-lived scopes, gating background jobs, SQLite projection limits, and JsonElement unwrapping.
---

# Umbraco EF Core Integration Notes

Merchello accesses the database through EF Core (EF Core 10 on `2.x`/`3.x` `.NET 10`; EF Core 11 on `4.x` `.NET 11`) and Umbraco's `EFCoreScope` (`IEFCoreScopeProvider<MerchelloDbContext>`). Umbraco 18 renamed the scope interface from `IEfCoreScope<T>` (Umbraco 17) to `IEFCoreScope<T>` (retained in Umbraco 19). All three release branches (`v17/main`, `v18/main`, `v19/main`) share identical tri-branch migration IDs generated on `v17/main`. Follow these core rules whenever code touches the database:

1. **Never parallelize DB calls with `Task.WhenAll`.**
2. **Never start manual transactions, await after `scope.Complete()`, or reuse an open `EFCoreScope` across I/O.**
3. **Always gate background jobs with `HostedServiceRuntimeGate`.**

## Rule 1: No `Task.WhenAll` with Database Calls

`EFCoreScope` tracks ambient scope via `AsyncLocal`. Concurrent DB calls corrupt ambient scope disposal (`The Scope being disposed is not the Ambient Scope`) or trigger MARS errors (`The connection does not support MultipleActiveResultSets`). Always `await` sequentially across controllers, services, strategies, and notification handlers.

## Rule 2: `EFCoreScope` Lifecycle & No Nested Transactions

`EFCoreScope` already owns an ambient transaction. Calling `db.Database.BeginTransactionAsync()` inside `ExecuteWithContextAsync()` throws `InvalidOperationException`. Never `await` after `scope.Complete()`, and never hold one `EFCoreScope` open across HTTP/disk I/O or nested service scopes and call `ExecuteWithContextAsync` a second time (causes 30s SQLite locks — use separate short read/write scopes).

```csharp
using var scope = scopeProvider.CreateScope();
await scope.ExecuteWithContextAsync(async db =>
{
    db.MyEntities.Add(entity);
    await db.SaveChangesAsync(ct);
    return true;
});
scope.Complete(); // Commits; omitting Complete() rolls back on disposal
```

Add `.AsNoTracking()` for read-only queries; use `.AsSplitQuery()` for multiple collection `Include()`s; rely on unique constraints + catching `DbUpdateException` for concurrency.

## Rule 3: Background Jobs (`HostedServiceRuntimeGate`)

Merchello registers **24 `BackgroundService` workers** in `MerchelloBuilderExtensions.BackgroundJobs.cs`. Singleton workers must isolate `AsyncLocal`, wait for `RuntimeLevel.Run` on a scheduling node, skip DB work while `ISeedDataInstallationState.IsInstalling`, retry transient SQLite locks, and create a fresh DI scope per cycle (iterating stores via `IStoreContext.BeginScope(...)` when store-scoped):

| Method | Behavior |
| --- | --- |
| `RunIsolatedAsync(run, ct)` | Suppresses `ExecutionContext` flow so HTTP `AsyncLocal` state never leaks into background workers. |
| `WaitForSchedulingNodeAsync(...)` / `WaitForRunLevelAsync(...)` | Polls `IRuntimeState.Level` until `RuntimeLevel.Run` and restricts clustered DB ticks to `ServerRole.Single` / `SchedulingPublisher`. |
| `ExecuteWithSqliteLockRetryAsync(op, logger, name, ct, maxAttempts = 4)` | Retries transient SQLite lock errors (codes `5`/`6`, `"database is locked"`) with linear backoff `min(1200ms, 200ms * attempt)`; passthrough on SQL Server. |
| `IsTransientSqliteLockException(ex)` | Recursively detects transient SQLite lock exceptions. |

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

## SQLite & Serialization Pitfalls

- **No `Min()`/`Max()` in EF `Select` projections:** SQLite throws `no such function: ef_min`. Project placeholders, load minimal columns separately, aggregate in memory, and patch DTOs (see `ProductService.QueryProductsSummary()`).
- **`JsonElement` unwrapping:** `Dictionary<string, object>` values (e.g. `ExtendedData`) deserialize as `System.Text.Json.JsonElement`. Always call `.UnwrapJsonElement()` before `Convert.*` or `.ToString()` (`Convert.ToDecimal(extendedData["Price"].UnwrapJsonElement())`).
- **Dual-provider migrations (SQLite & SQL Server):** `MerchelloDbContext` auto-detects Umbraco's DB provider; `RunMerchMigration` runs pending migrations on `UmbracoApplicationStartedNotification` (`SqliteMigrationProvider` enables `PRAGMA journal_mode=WAL;`). Always generate migrations for both `Merchello.Core.Sqlite` and `Merchello.Core.SqlServer` together via `.\scripts\add-migration.ps1`.

**Key files:** `src/Merchello.Core/Data/Context/MerchelloDbContext.cs`, `src/Merchello.Core/Shared/Services/HostedServiceRuntimeGate.cs`, `src/Merchello.Core/Shared/Extensions/JsonElementExtensions.cs`, `scripts/add-migration.ps1`, [docs/internal/ef-core-and-migrations.md](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/ef-core-and-migrations.md).

## Related Guides

- [Entity Relationships](entity-relationships.md) | [Background Jobs](../background-jobs/background-jobs.md)
- [Notification System](../notifications/notification-system.md) | [Custom Order Grouping](../extending/custom-order-grouping.md)
