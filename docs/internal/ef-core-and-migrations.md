# EF Core, Multi-Provider Migrations, and Background Job Safety

Verified against `src/Merchello.Core/Data/`, `src/Merchello.Core.Sqlite/`, `src/Merchello.Core.SqlServer/`, and `HostedServiceRuntimeGate.cs`.

## 1. Multi-Provider EF Core Architecture (SQLite + SQL Server)

Separate migration assemblies share one `MerchelloDbContext` (`src/Merchello.Core/Data/Context/MerchelloDbContext.cs`):

| Project | Key Types | `ProviderName` |
| --- | --- | --- |
| `Merchello.Core` | `MerchelloDbContext`, `IMerchelloMigrationProvider`, `IMerchelloMigrationProviderSetup`, `RunMerchMigration`, `JsonDbFunctions`, `MerchelloSqliteLocks`, `MerchelloEfCoreScopeExtensions` | Shared |
| `Merchello.Core.Sqlite` | `SqliteDbContextFactory`, `SqliteMigrationProvider` (abandoned `__EFMigrationsLock` recovery + bounded `MigrateAsync` + `PRAGMA journal_mode=WAL;` + idempotent `umbracoLock` row `-9001` seeding), `EFCoreSqliteComposer`, `Migrations/` | `Microsoft.Data.Sqlite` (also `Microsoft.Data.SQLite`) |
| `Merchello.Core.SqlServer` | `SqlServerDbContextFactory`, `SqlServerMigrationProvider`, `EFCoreSqlServerComposer`, `Migrations/` | `Microsoft.Data.SqlClient` |

### Runtime Registration & Startup Migration
1. `MerchelloBuilderExtensions.Configuration.cs` registers `MerchelloDbContext` via `AddUmbracoDbContext(..., shareUmbracoConnection: true)` + `UseUmbracoDatabaseProvider(serviceProvider)` (ignores `SqlServerEventId.SavepointsDisabledBecauseOfMARS` and `RelationalEventId.MultipleCollectionIncludeWarning`).
2. `Merchello.csproj` references both `Merchello.Core.Sqlite` and `Merchello.Core.SqlServer` so their `IComposer`s auto-register `IMerchelloMigrationProvider`.
3. `RunMerchMigration` (and all Merchello startup handlers) run primarily on `UmbracoApplicationStartingNotification` (awaited before Kestrel accepts requests on cold boot and before `IContentRoutingReadiness.MarkReady()` on restarts), with an automatic retry-only pass on `UmbracoApplicationStartedNotification` for any incomplete step. Every startup step is bounded by `StartupStepGuard` (timeout + fault isolation; each migration provider has its own limit, which `SqlServerMigrationProvider.LongMigrations` extends for a migration that writes every row of a table) and tracked in `IMerchelloStartupState` (reset on `UmbracoApplicationStoppingNotification`). `MerchelloMigrationReadinessMiddleware` (pre-routing) holds requests briefly during any in-flight migration and returns `503 Service Unavailable` with `Retry-After` rather than leaking raw database errors. When the migrations failed in both passes, `StartupRecoveryJob` repeats the same steps after 15 seconds, then less often (at most 5 minutes apart), and gives up after an hour with a critical log entry. It only calls the ordinary handlers, so detection of a v1 upgrade and the migration locks work as in a normal start. These attempts (`StartupRecoveryNotification`) do not set `IsMigrating`, so the middleware lets requests through and the Backoffice stays reachable. A history with only the v1 migrations, or with an unfinished 2.0.0, counts as a v1 upgrade only when the v1 tables hold data; without any rows it is a new site whose first start was interrupted.
4. `SqliteMigrationProvider` clears stale/abandoned EF Core `__EFMigrationsLock` rows (left behind if a previous process was killed mid-migration) before migrating so subsequent boots never hang silently. A lock row older than the migration limit (5 minutes) plus one minute is cleared at once. A newer one is cleared after 10 seconds without a sign of life: another process that migrates holds SQLite's write lock nearly all the time, and it is gone at once when that process dies. Any writer counts as a sign of life, so a busy site can delay this up to the limit.
5. **Migration time limit:** both providers give the commands of `MigrateAsync` their own 5-minute limit (the default is 30 seconds per command), only on the context that runs the migrations. On SQL Server a second server waits for EF Core's migration lock inside such a command, so it waits up to the same limit. On SQLite the limit is how long a command waits for another writer.
6. **v1 upgrade detection fails closed:** `RunMerchMigration` changes nothing until it has read the migration history and saved a detected v1 upgrade (`IUpgradeStateStore.RecordV1UpgradeDetected` throws when it cannot save). Otherwise `UnpaidInvoiceExpirationJob` would cancel old invoices without the pause. When an earlier start stopped inside the 2.0.0 migrations and left no flag, the upgrade is recognised from the store's rows; databases that finished them are never paused again.

### Adding Migrations & Tri-Branch ID Parity (CRITICAL)
- Always run `.\scripts\add-migration.ps1` on **`v17/main`** (generates paired SQLite + SQL Server migrations in `src/Merchello.Core.{Sqlite,SqlServer}/Migrations/`; check `Migrations/` for latest count). Never add migrations manually, for one provider only, or on `v18/main` / `v19/main`.
- **Tri-branch migration ID parity (`v17/main` → `v18/main` → `v19/main`):** Generate every migration *once* on `v17/main` and merge/cherry-pick the exact same migration files (identical timestamps/IDs) onto `v18/main` and `v19/main` so Umbraco `17 → 18`, `17 → 19`, and `18 → 19` upgrades never collide on duplicate `CREATE TABLE`/`ADD COLUMN`. **Never scaffold migrations on `v19/main`** — EF Core 11 snapshots use `.NET 11`/EF 11 metadata incompatible with EF Core 10.
- **EF Core 11 pending-model-changes gate (`v19/main`):** `DualProviderMigrationParityTests` includes `S14_07_BothProviders_HaveNoPendingModelChanges` (and `dotnet ef migrations has-pending-model-changes`) verifying that the EF Core 10-generated migrations produce zero model drift on EF Core 11 for both SQLite and SQL Server. Matching Umbraco 19's `UseSqlServer(...)` default, SQL Server 2022 (compatibility level `160`) is the `4.x` minimum.
- **Multi-Store paired filtered unique indexes:** When scoping unique indexes by nullable `StoreId` (e.g. `ProviderConfiguration`, `ShippingOption`, etc.), define **paired filtered unique indexes** across SQLite + SQL Server: `WHERE [StoreId] IS NULL` (legacy/global rows) and `WHERE [StoreId] IS NOT NULL` (including `StoreId`).
- **Multi-Store scoping:** Enforced at the service layer via `IStoreContext` (no EF global `HasQueryFilter` on `MerchelloDbContext`, avoiding accidental bypass/admin-query conflicts).

## 2. Data Access & Transaction Rules (`EFCoreScope`)

Inject `IEFCoreScopeProvider<MerchelloDbContext>` in services only (never controllers):
```csharp
// Pure read scope (stays BEGIN DEFERRED on SQLite for 100% concurrent WAL reads):
using var readScope = scopeProvider.CreateScope();
var entity = await readScope.ExecuteWithContextAsync(async db =>
    await db.Products.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct));
readScope.Complete();

// Write scope (promotes SQLite deferred transaction before the first SELECT; pass-through on SQL Server):
using var scope = scopeProvider.CreateScope();
var result = await scope.ExecuteWriteWithContextAsync(async db =>
{
    var entity = await db.Products.FirstOrDefaultAsync(x => x.Id == id, ct);
    await db.SaveChangesAsync(ct);
    return entity;
}, ct);
scope.Complete();
```

### SQLite WAL Write-Scope Promotion (`SQLITE_BUSY_SNAPSHOT` Prevention)
Umbraco wraps SQLite connections with `SqliteAddPreferDeferredInterceptor` (`BEGIN DEFERRED`), which keeps concurrent WAL readers fast. However, if a mutating `EFCoreScope` executes a `SELECT` before its first write and another writer commits in between, SQLite fails the read-to-write upgrade with `SQLITE_BUSY_SNAPSHOT` (`Error 5 / 517`) and `Microsoft.Data.Sqlite` stalls for the full 30-second command timeout.
- **Never remove `SqliteAddPreferDeferredInterceptor`** — pure read scopes (`ExecuteWithContextAsync`) stay `BEGIN DEFERRED` and remain concurrent in WAL mode.
- **Always use `scope.ExecuteWriteWithContextAsync(...)` (enforced by `MERCH041`)** for any `EFCoreScope` that calls `SaveChangesAsync`, `SaveChangesAsyncLogged`, `SaveChanges`, `ExecuteUpdateAsync`, `ExecuteDeleteAsync`, or mutating `ExecuteSql*` (or call `await db.EnsureSqliteWriteLockAsync(ct)` before the first `SELECT` in conditional-write scopes).
- **How promotion works (`MerchelloEfCoreScopeExtensions`):**
  1. Immediately returns on SQL Server (`!db.Database.IsSqlite()` — zero extra SQL and zero global lock contention), when no transaction is active, or when the ambient `DbTransaction` was already promoted (re-entrant nested scopes tracked via `ConditionalWeakTable<DbTransaction, object>`).
  2. Executes `UPDATE umbracoLock SET value = (CASE WHEN value = 1 THEN -1 ELSE 1 END) WHERE id = -9001;` (`MerchelloSqliteLocks.WriteLockId = -9001`, `WriteLockName = "Merchello.SqliteWrite"`) as statement #1 (before any `SELECT`), promoting the deferred transaction to a `RESERVED` write lock identically to Umbraco's `SqliteDistributedLockingMechanism`.
  3. Row `-9001` is seeded idempotently on startup in `SqliteMigrationProvider.ApplySqliteConcurrencyPragmasAsync` (zero EF Core migrations), self-heals at runtime if missing (`rowsAffected == 0`), and gracefully falls back in isolated SQLite unit-test databases that lack `umbracoLock`.
  4. Delegates to `IEFCoreScope<MerchelloDbContext>.ExecuteWithContextAsync(...)` so existing `Moq` setups stay compatible.
- **Umbraco services that read before they write (`IUserGroupService.UpdateAsync` and others)** have the same problem in Umbraco's own scope. When other code writes at that moment, for example uSync's background start during a first start, take a lock first: `using var scope = coreScopeProvider.CreateCoreScope(); scope.EagerWriteLock(...)` as the first statement, as in `StartupUserGroupUpdate`. Keep that scope short and never open an `EFCoreScope` around it.
- **Saving a member (`IMemberManager`, `IMemberSignInManager`)** has it too, twice: in the save itself, and in Umbraco's handlers that update the relations afterwards. Umbraco then retries for about 10 minutes and the request hangs. Always go through `IMemberSaveScope.RunAsync(...)`, which takes the lock first for both. Deleting a member does not need it.
- **Keep Umbraco's SQLite timeout & package boundaries intact:** Do **not** register a custom `PRAGMA busy_timeout` interceptor or reference `Umbraco.Cms.Persistence.Sqlite` from `Merchello.Core.Sqlite` (Umbraco's own `Umbraco.Cms.Persistence.EFCore.Sqlite` intentionally stays independent of the NPoco SQLite provider so SQL Server hosts don't pull in `SqliteComposer`, and Umbraco relies on `Microsoft.Data.Sqlite`'s managed `CommandTimeout` retry loop — configured via `GlobalSettings:DatabaseCommandTimeout` — rather than native C `PRAGMA busy_timeout`, which would override shorter timeouts and ignore `CancellationToken`). Also never use `Cache=Shared` on file-backed WAL SQLite connection strings (Umbraco's `ConfigureSqliteConnectionStringCacheMode` strips it because shared-cache table locking causes `SQLITE_LOCKED`).

**Critical pitfalls (enforced by `Merchello.ArchitectureAnalyzers`):**
- **Write scopes must promote on SQLite (`MERCH041`):** Use `scope.ExecuteWriteWithContextAsync(...)` for every mutating `EFCoreScope`; keep pure read scopes on `ExecuteWithContextAsync(...)` (for usually-read, occasionally-write methods like `CheckoutService.GetBasket`, split into a pure read scope and an on-demand `ExecuteWriteWithContextAsync` scope).
- **No nested transactions (`MERCH004`):** Never call `db.Database.BeginTransactionAsync()` inside `ExecuteWithContextAsync()` or `ExecuteWriteWithContextAsync()`; rely on `EFCoreScope`'s transaction + unique constraints + `DbUpdateException`.
- **No `await` after `scope.Complete()` (`MERCH029`):** Dispose the scope immediately after completing.
- **One `Execute[Write]WithContextAsync` per `EFCoreScope` across I/O or nested scopes (`MERCH028` — SQLite CRITICAL):** Never hold a scope open across disk/HTTP I/O or nested service scopes and call `Execute[Write]WithContextAsync` a second time — causes 30s `SQLite Error 5: 'database is locked'` with `shareUmbracoConnection: true`. Use a short read scope (`AsNoTracking()`, `readScope.Complete()`), perform async I/O outside any scope, then open a short write scope (see `DataSyncService.CommitSessionAsync()`).
- **SQL Server deadlocks (error 1205):** Prevent them first: lock, then do all reads, then write once. For a write that must not be lost, wrap the whole scope in `TransientDatabaseRetry.ExecuteAsync(...)` (at most 5 attempts; it also covers SQLite locks). The operation creates its own scope, resets its results, and leaves notifications and calls to other systems until afterwards. EF Core wraps a deadlock in `InvalidOperationException`, so test with `TransientDatabaseRetry.IsSqlServerDeadlock(ex)`. On `v19/main` it also covers `DbQueryConcurrencyException`: EF Core 11 throws it when rows change between the parts of a split query, where earlier versions left rows out.
- **Split queries & paging (`MERCH025`, `MERCH027`):** Use `.AsSplitQuery()` for multiple collection `.Include()`s; never paginate in memory after `.ToListAsync()`.
- **No SQLite projection `Min()`/`Max()` or `ef_compare` decimal filters under wrapped connections (`MERCH010`):** Fails with `no such function: ef_min` / `no such function: ef_compare` (under MiniProfiler's `ProfiledDbConnection`). Select minimal columns, aggregate/filter in memory, patch DTOs (`ProductService.QueryProductsSummary()`, `GiftCardService.ProcessExpirationsAsync()`).
- **Dates are UTC:** The database keeps no time zone. `MerchelloDbContext.ReadDatesAsUtc` gives every `DateTime` property without a converter of its own one that marks the value as UTC when it is read and converts a local time when it is saved, so a new property needs nothing (`UtcDateTests` checks the whole model). Always write `DateTime.UtcNow`. A projection of `.Date` comes back without the mark.
- **`JsonElement` unwrapping:** Call `.UnwrapJsonElement()` on `Dictionary<string, object>` / `ExtendedData` entries before `Convert.*`/`.ToString()`.
- **Concurrency-token auto-rotation (`MERCH044`):** Every entity mapped with `.IsConcurrencyToken()` MUST rotate automatically in `MerchelloDbContext.UpdateConcurrencyTokens()` (covering `Basket`, `ProtocolSession`, `ProductWarehouse`, `GiftCard`, `Return`, and `Shipment`; verified dynamically via `EfCoreAuditRegressionTests.S14_09_AllConcurrencyTokenEntities_AutoRotateTokenOnSaveChangesAsync`).
- **Real SQLite WAL concurrency tests:** `ServiceTestFixture` uses `TestEfCoreScopeProviderProxy` (eager transaction on `CreateScope()`). For true concurrent read-before-write financial/inventory race tests, use `DeferredWalConcurrencyFixture` (file-backed WAL + `SqlitePreferDeferredTransactionsConnection` + independent pooled connections + barrier synchronization; see `FinancialRaceConditionTests`).

## 3. Background Jobs & SQLite Lock Handling (`HostedServiceRuntimeGate`)

`HostedServiceRuntimeGate` (`src/Merchello.Core/Shared/Services/HostedServiceRuntimeGate.cs`) prevents SQLite single-writer lock contention (`SQLITE_BUSY`=5, `SQLITE_LOCKED`=6), `AsyncLocal` scope leakage, and premature pre-migration queries:

| Method | Behavior |
| --- | --- |
| `RunIsolatedAsync(run, ct)` | Wraps `Task.Run(() => run(ct))` inside `ExecutionContext.SuppressFlow()` so `AsyncLocal` scope state cannot leak (compatible with `.NET 11` runtime async; guarded by `HostedServiceRuntimeGateTests`) |
| `WaitForRunLevelAsync(...)` | Polls `IRuntimeState.Level` every 2s until `RuntimeLevel.Run` (per-node memory jobs) |
| `WaitForSchedulingNodeAsync(...)` / `ShouldExecuteTick(...)` | Restricts clustered DB jobs to `ServerRole.Single` / `SchedulingPublisher` (10s re-check for failover) |
| `ExecuteWithSqliteLockRetryAsync(op, ..., maxAttempts = 4)` | Retries SQLite errors 5/6/262 or `"database [table] is locked"` (walking `InnerException`) with linear backoff `min(1200ms, 200ms * attempt)`; passthrough on SQL Server |

### Mandatory Background Job Pattern
1. Override `ExecuteAsync` with `HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken)`.
2. Gate startup with `WaitForSchedulingNodeAsync(...)` (or `WaitForRunLevelAsync(...)` for memory-only jobs), then wait an initial delay (e.g. 30s) for migrations.
3. Loop with `PeriodicTimer`; check `ShouldExecuteTick(...)`, **skip DB work while `ISeedDataInstallationState.IsInstalling` is `true`**, and wrap each DB cycle in `ExecuteWithSqliteLockRetryAsync(...)`.
4. Iterate stores via `MultiStoreBackgroundJobHelper` / `IStoreContext.BeginScope(storeId)` where store-scoped: `ForEachStoreAsync(...)` includes archived stores and is for work that finishes existing business (held or unpaid orders, deliveries, polling); `ForEachActiveStoreAsync(...)` is for new business and reminders. `ArchivedStoreJobTests` lists the choice for every job (`MultiStoreBackgroundJobHelper` wraps both store discovery and each per-store callback in `ExecuteWithSqliteLockRetryAsync` with a fresh DI/store scope per retry before fault-isolating final errors).
5. Catch missing-table startup errors (`"no such table"` / `"Invalid object name"`) at `Debug` and skip cleanly; resolve scoped services via `IServiceScopeFactory.CreateScope()` per cycle.
