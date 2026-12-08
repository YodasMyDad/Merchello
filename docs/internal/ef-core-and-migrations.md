# EF Core, Multi-Provider Migrations, and Background Job Safety

Verified against `src/Merchello.Core/Data/`, `src/Merchello.Core.Sqlite/`, `src/Merchello.Core.SqlServer/`, and `HostedServiceRuntimeGate.cs`.

## 1. Multi-Provider EF Core Architecture (SQLite + SQL Server)

Merchello uses separate migration assemblies per provider sharing one `MerchelloDbContext` (`src/Merchello.Core/Data/Context/MerchelloDbContext.cs`):

| Project | Key Types | `ProviderName` |
| --- | --- | --- |
| `Merchello.Core` | `MerchelloDbContext`, `IMerchelloMigrationProvider`, `IMerchelloMigrationProviderSetup`, `RunMerchMigration`, `JsonDbFunctions` | Shared |
| `Merchello.Core.Sqlite` | `SqliteDbContextFactory` (`IDesignTimeDbContextFactory`), `SqliteMigrationProvider` (runs `MigrateAsync` + `PRAGMA journal_mode=WAL;`), `SqliteMigrationProviderSetup`, `EFCoreSqliteComposer`, `Migrations/` | `Microsoft.Data.Sqlite` (also matches `Microsoft.Data.SQLite`) |
| `Merchello.Core.SqlServer` | `SqlServerDbContextFactory`, `SqlServerMigrationProvider`, `SqlServerMigrationProviderSetup`, `EFCoreSqlServerComposer`, `Migrations/` | `Microsoft.Data.SqlClient` |

### Runtime Registration & Startup Migration
1. `MerchelloBuilderExtensions.Configuration.cs` (called from `Startup.AddMerchello()`) registers `MerchelloDbContext` via `AddUmbracoDbContext(..., shareUmbracoConnection: true)` + `options.UseUmbracoDatabaseProvider(serviceProvider)` (auto-detects Umbraco's configured provider and ignores `SqlServerEventId.SavepointsDisabledBecauseOfMARS` and `RelationalEventId.MultipleCollectionIncludeWarning`).
2. `Merchello.csproj` references both `Merchello.Core.Sqlite` and `Merchello.Core.SqlServer` so their `IComposer` implementations auto-register `IMerchelloMigrationProvider`.
3. `RunMerchMigration` (`INotificationAsyncHandler<UmbracoApplicationStartedNotification>`) skips unless `IRuntimeState.Level == RuntimeLevel.Run`, matches `ConnectionStrings.ProviderName` to an `IMerchelloMigrationProvider`, and executes `MigrateAsync(ct)` with the provider's `MigrationsAssembly`.

### Adding Migrations
Always use `.\scripts\add-migration.ps1` (generates matching SQLite and SQL Server migrations using each provider project as both `--project` and `--startup-project`). Never create migrations manually or for only one provider. Each provider currently carries 12 migrations (latest: `AddMcpServerAndActionProposals`).

## 2. Data Access & Transaction Rules (`EFCoreScope`)

Inject `IEFCoreScopeProvider<MerchelloDbContext>` in services (never controllers):
```csharp
using var scope = scopeProvider.CreateScope();
var result = await scope.ExecuteWithContextAsync(async db =>
{
    var entity = await db.Products.FirstOrDefaultAsync(x => x.Id == id, ct);
    // mutations...
    await db.SaveChangesAsync(ct);
    return entity;
});
scope.Complete();
```

**Critical pitfalls:**
- **No nested transactions:** Never call `db.Database.BeginTransactionAsync()` inside `ExecuteWithContextAsync()`; `EFCoreScope` already owns a transaction (`InvalidOperationException: The connection is already in a transaction`). Use unique constraints + `DbUpdateException` handling for concurrency.
- **One `ExecuteWithContextAsync` per `EFCoreScope` across async I/O or nested scopes (SQLite CRITICAL):** Never hold a single `EFCoreScope` open across disk I/O, HTTP calls, or nested service calls (which open their own `EFCoreScope`) and then call `scope.ExecuteWithContextAsync` a second time to write. On real file-backed SQLite (`shareUmbracoConnection: true`), that pattern causes a 30-second self-lock (`SQLite Error 5: 'database is locked'`). Instead, complete a short read-only scope (`AsNoTracking()`, `readScope.Complete()`), run async I/O/validation outside any scope, and open a short dedicated write scope (reference: `DataSyncService.CommitSessionAsync()` and `ShippingOptionService`).
- **No SQLite projection `Min()`/`Max()`:** SQLite fails EF translation (`no such function: ef_min`). Select placeholders, load minimal columns, group/aggregate in memory, and patch DTOs (reference: `ProductService.QueryProductsSummary()`).
- **`JsonElement` unwrapping:** Always call `.UnwrapJsonElement()` on `Dictionary<string, object>` / `ExtendedData` entries before `Convert.*` or `.ToString()`.

## 3. Background Jobs & SQLite Lock Handling (`HostedServiceRuntimeGate`)

SQLite serializes all writes on a single file lock (throwing `SQLITE_BUSY` error 5 or `SQLITE_LOCKED` error 6 under concurrent writes). Additionally, Umbraco's `EFCoreScope` uses `AsyncLocal` state that can leak across background workers, and jobs must not query before `RuntimeLevel.Run` or before migrations finish.

`HostedServiceRuntimeGate` (`src/Merchello.Core/Shared/Services/HostedServiceRuntimeGate.cs`) solves all three:

| Method | Behavior |
| --- | --- |
| `RunIsolatedAsync(run, ct)` | Wraps loop in `ExecutionContext.SuppressFlow()` so `AsyncLocal` scope state cannot leak from HTTP pipeline |
| `WaitForRunLevelAsync(runtimeState, logger, name, ct)` | Polls `IRuntimeState.Level` every 2s until `RuntimeLevel.Run` |
| `WaitForSchedulingNodeAsync(runtimeState, serverRoleAccessor, logger, name, ct)` / `ShouldExecuteTick(...)` | Waits for `RuntimeLevel.Run` and restricts clustered DB jobs to `ServerRole.Single` / `ServerRole.SchedulingPublisher` (re-checks every 10s for failover promotion) |
| `ExecuteWithSqliteLockRetryAsync(op, logger, name, ct, maxAttempts = 4)` | Retries `SqliteException` codes 5/6 or `"database is locked"` / `"database table is locked"` (recursively walks `InnerException` including `DbUpdateException`) with linear backoff `min(1200ms, 200ms * attempt)`. Zero-overhead passthrough on SQL Server |

### Mandatory Background Job Pattern
1. Override `ExecuteAsync` with `HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken)`.
2. Gate startup with `await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(...)` (or `WaitForRunLevelAsync(...)` for per-node memory jobs), then wait an initial delay (e.g. 30s) for migrations.
3. Loop with `PeriodicTimer`; check `ShouldExecuteTick(...)` and wrap each DB cycle in `ExecuteWithSqliteLockRetryAsync(...)`.
4. Catch missing-table startup errors (`"no such table"` on SQLite / `"Invalid object name"` on SQL Server) at `Debug` level and skip cleanly.
5. Resolve scoped services via `IServiceScopeFactory.CreateScope()` per cycle (never constructor-inject scoped services into a singleton `BackgroundService`).
