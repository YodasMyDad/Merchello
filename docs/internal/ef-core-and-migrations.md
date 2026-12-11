# EF Core, Multi-Provider Migrations, and Background Job Safety

Verified against `src/Merchello.Core/Data/`, `src/Merchello.Core.Sqlite/`, `src/Merchello.Core.SqlServer/`, and `HostedServiceRuntimeGate.cs`.

## 1. Multi-Provider EF Core Architecture (SQLite + SQL Server)

Separate migration assemblies share one `MerchelloDbContext` (`src/Merchello.Core/Data/Context/MerchelloDbContext.cs`):

| Project | Key Types | `ProviderName` |
| --- | --- | --- |
| `Merchello.Core` | `MerchelloDbContext`, `IMerchelloMigrationProvider`, `IMerchelloMigrationProviderSetup`, `RunMerchMigration`, `JsonDbFunctions` | Shared |
| `Merchello.Core.Sqlite` | `SqliteDbContextFactory`, `SqliteMigrationProvider` (`MigrateAsync` + `PRAGMA journal_mode=WAL;`), `EFCoreSqliteComposer`, `Migrations/` | `Microsoft.Data.Sqlite` (also `Microsoft.Data.SQLite`) |
| `Merchello.Core.SqlServer` | `SqlServerDbContextFactory`, `SqlServerMigrationProvider`, `EFCoreSqlServerComposer`, `Migrations/` | `Microsoft.Data.SqlClient` |

### Runtime Registration & Startup Migration
1. `MerchelloBuilderExtensions.Configuration.cs` registers `MerchelloDbContext` via `AddUmbracoDbContext(..., shareUmbracoConnection: true)` + `UseUmbracoDatabaseProvider(serviceProvider)` (ignores `SqlServerEventId.SavepointsDisabledBecauseOfMARS` and `RelationalEventId.MultipleCollectionIncludeWarning`).
2. `Merchello.csproj` references both `Merchello.Core.Sqlite` and `Merchello.Core.SqlServer` so their `IComposer`s auto-register `IMerchelloMigrationProvider`.
3. `RunMerchMigration` (`UmbracoApplicationStartedNotification`) skips unless `IRuntimeState.Level == RuntimeLevel.Run`, matches `ConnectionStrings.ProviderName`, and runs `MigrateAsync(ct)`.

### Adding Migrations & Tri-Branch ID Parity (CRITICAL)
- Always run `.\scripts\add-migration.ps1` on **`v17/main`** (generates paired SQLite + SQL Server migrations in `src/Merchello.Core.{Sqlite,SqlServer}/Migrations/`; check `Migrations/` for latest count). Never add migrations manually, for one provider only, or on `v18/main` / `v19/main`.
- **Tri-branch migration ID parity (`v17/main` → `v18/main` → `v19/main`):** Generate every migration *once* on `v17/main` and merge/cherry-pick the exact same migration files (identical timestamps/IDs) onto `v18/main` and `v19/main` so Umbraco `17 → 18`, `17 → 19`, and `18 → 19` upgrades never collide on duplicate `CREATE TABLE`/`ADD COLUMN`. **Never scaffold migrations on `v19/main`** — EF Core 11 snapshots use `.NET 11`/EF 11 metadata incompatible with EF Core 10.
- **EF Core 11 pending-model-changes gate (`v19/main`):** `DualProviderMigrationParityTests` includes `S14_07_BothProviders_HaveNoPendingModelChanges` (and `dotnet ef migrations has-pending-model-changes`) verifying that the EF Core 10-generated migrations produce zero model drift on EF Core 11 for both SQLite and SQL Server. Matching Umbraco 19's `UseSqlServer(...)` default, SQL Server 2022 (compatibility level `160`) is the `4.x` minimum.
- **Multi-Store paired filtered unique indexes:** When scoping unique indexes by nullable `StoreId` (e.g. `ProviderConfiguration`, `ShippingOption`, etc.), define **paired filtered unique indexes** across SQLite + SQL Server: `WHERE [StoreId] IS NULL` (legacy/global rows) and `WHERE [StoreId] IS NOT NULL` (including `StoreId`).
- **Multi-Store scoping:** Enforced at the service layer via `IStoreContext` (no EF global `HasQueryFilter` on `MerchelloDbContext`, avoiding accidental bypass/admin-query conflicts).

## 2. Data Access & Transaction Rules (`EFCoreScope`)

Inject `IEFCoreScopeProvider<MerchelloDbContext>` in services only (never controllers):
```csharp
using var scope = scopeProvider.CreateScope();
var result = await scope.ExecuteWithContextAsync(async db =>
{
    var entity = await db.Products.FirstOrDefaultAsync(x => x.Id == id, ct);
    await db.SaveChangesAsync(ct);
    return entity;
});
scope.Complete();
```

**Critical pitfalls (enforced by `Merchello.ArchitectureAnalyzers`):**
- **No nested transactions:** Never call `db.Database.BeginTransactionAsync()` inside `ExecuteWithContextAsync()`; rely on `EFCoreScope`'s transaction + unique constraints + `DbUpdateException`.
- **No `await` after `scope.Complete()`:** Dispose the scope immediately after completing.
- **One `ExecuteWithContextAsync` per `EFCoreScope` across I/O or nested scopes (SQLite CRITICAL):** Never hold a scope open across disk/HTTP I/O or nested service scopes and call `ExecuteWithContextAsync` a second time to write — causes 30s `SQLite Error 5: 'database is locked'` with `shareUmbracoConnection: true`. Use a short read scope (`AsNoTracking()`, `readScope.Complete()`), perform async I/O outside any scope, then open a short write scope (see `DataSyncService.CommitSessionAsync()`).
- **Split queries & paging:** Use `.AsSplitQuery()` for multiple collection `.Include()`s; never paginate in memory after `.ToListAsync()`.
- **No SQLite projection `Min()`/`Max()`:** Fails with `no such function: ef_min`. Select minimal columns, group/aggregate in memory, patch DTOs (`ProductService.QueryProductsSummary()`).
- **`JsonElement` unwrapping:** Call `.UnwrapJsonElement()` on `Dictionary<string, object>` / `ExtendedData` entries before `Convert.*`/`.ToString()`.

## 3. Background Jobs & SQLite Lock Handling (`HostedServiceRuntimeGate`)

`HostedServiceRuntimeGate` (`src/Merchello.Core/Shared/Services/HostedServiceRuntimeGate.cs`) prevents SQLite single-writer lock contention (`SQLITE_BUSY`=5, `SQLITE_LOCKED`=6), `AsyncLocal` scope leakage, and premature pre-migration queries:

| Method | Behavior |
| --- | --- |
| `RunIsolatedAsync(run, ct)` | Wraps `Task.Run(() => run(ct))` inside `ExecutionContext.SuppressFlow()` so `AsyncLocal` scope state cannot leak (compatible with `.NET 11` runtime async; guarded by `HostedServiceRuntimeGateTests`) |
| `WaitForRunLevelAsync(...)` | Polls `IRuntimeState.Level` every 2s until `RuntimeLevel.Run` (per-node memory jobs) |
| `WaitForSchedulingNodeAsync(...)` / `ShouldExecuteTick(...)` | Restricts clustered DB jobs to `ServerRole.Single` / `SchedulingPublisher` (10s re-check for failover) |
| `ExecuteWithSqliteLockRetryAsync(op, ..., maxAttempts = 4)` | Retries SQLite errors 5/6 or `"database [table] is locked"` (walking `InnerException`) with linear backoff `min(1200ms, 200ms * attempt)`; passthrough on SQL Server |

### Mandatory Background Job Pattern
1. Override `ExecuteAsync` with `HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken)`.
2. Gate startup with `WaitForSchedulingNodeAsync(...)` (or `WaitForRunLevelAsync(...)` for memory-only jobs), then wait an initial delay (e.g. 30s) for migrations.
3. Loop with `PeriodicTimer`; check `ShouldExecuteTick(...)`, **skip DB work while `ISeedDataInstallationState.IsInstalling` is `true`**, and wrap each DB cycle in `ExecuteWithSqliteLockRetryAsync(...)`.
4. Iterate active stores via `MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(...)` / `IStoreContext.BeginScope(storeId)` where store-scoped (`MultiStoreBackgroundJobHelper` wraps both store discovery and each per-store callback in `ExecuteWithSqliteLockRetryAsync` with a fresh DI/store scope per retry before fault-isolating final errors).
5. Catch missing-table startup errors (`"no such table"` / `"Invalid object name"`) at `Debug` and skip cleanly; resolve scoped services via `IServiceScopeFactory.CreateScope()` per cycle.
