---
description: Essential Umbraco EFCoreScope rules for Merchello, covering avoiding Task.WhenAll and nested transactions, gating background jobs, SQLite projection limits, and JsonElement unwrapping.
---

# Umbraco EF Core Integration Notes

Merchello accesses the database through EF Core and Umbraco's `EFCoreScope` (`IEFCoreScopeProvider<MerchelloDbContext>`). Note that Umbraco 18 renamed the scope interface from `IEfCoreScope<T>` (Umbraco 17) to `IEFCoreScope<T>` (capital `FC`). Follow these three rules whenever code touches the database:

1. **Never parallelize database calls with `Task.WhenAll`.**
2. **Never start manual transactions inside `ExecuteWithContextAsync`.**
3. **Always gate background jobs with `HostedServiceRuntimeGate`.**

## Rule 1: No `Task.WhenAll` with Database Calls

`EFCoreScope` tracks the ambient scope via `AsyncLocal`. Running concurrent database calls under `Task.WhenAll` corrupts ambient scope disposal (`The Scope being disposed is not the Ambient Scope`) or triggers MARS errors (`The connection does not support MultipleActiveResultSets`).

```csharp
// WRONG: parallel DB calls corrupt ambient EFCoreScope state
await Task.WhenAll(
    invoiceService.GetInvoiceAsync(invoiceId, ct),
    customerService.GetByIdAsync(customerId, ct));

// CORRECT: await sequentially
var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
var customer = await customerService.GetByIdAsync(customerId, ct);
```

This applies across controllers, services, strategies, and notification handlers.

## Rule 2: No Nested Transactions

`EFCoreScope` already owns an ambient transaction. Calling `db.Database.BeginTransactionAsync()` inside `ExecuteWithContextAsync()` throws `InvalidOperationException: The connection is already in a transaction`.

```csharp
// CORRECT: rely on EFCoreScope's transaction
using var scope = scopeProvider.CreateScope();
await scope.ExecuteWithContextAsync(async db =>
{
    db.MyEntities.Add(entity);
    await db.SaveChangesAsync(ct);
    return true;
});
scope.Complete(); // Commits; omitting Complete() rolls back on disposal
```

For read-only queries, add `.AsNoTracking()`. For concurrency control, rely on unique constraints and catch `DbUpdateException`.

## Rule 3: Background Jobs (`HostedServiceRuntimeGate`)

Merchello registers 16 `BackgroundService` workers in `MerchelloBuilderExtensions.BackgroundJobs.cs` (called by `Startup.AddMerchello()`). Singleton background services must isolate `AsyncLocal` state, wait for `RuntimeLevel.Run`, handle SQLite's single-writer lock contention, tolerate missing tables before startup migrations finish, and create a fresh DI scope per cycle.

| Method | Behavior |
| --- | --- |
| `RunIsolatedAsync(run, ct)` | Suppresses `ExecutionContext` flow so HTTP `AsyncLocal` scope state cannot leak into background workers. |
| `WaitForRunLevelAsync(runtimeState, logger, name, ct)` | Polls `IRuntimeState.Level` every 2 seconds until `RuntimeLevel.Run`. |
| `ExecuteWithSqliteLockRetryAsync(op, logger, name, ct, maxAttempts = 4)` | Retries transient SQLite lock failures (error codes `5`/`6` or `"database is locked"` / `"database table is locked"`, walking `InnerException` and `DbUpdateException`) with linear backoff `min(1200ms, 200ms * attempt)`. Zero-overhead passthrough on SQL Server. |
| `IsTransientSqliteLockException(ex)` | Detects transient SQLite lock errors recursively. |

```csharp
public class MyBackgroundJob(
    IServiceScopeFactory serviceScopeFactory,
    IRuntimeState runtimeState,
    ILogger<MyBackgroundJob> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForRunLevelAsync(
                runtimeState, logger, nameof(MyBackgroundJob), stoppingToken))
            return;

        try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
        catch (OperationCanceledException) { return; }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    () => DoWorkAsync(stoppingToken), logger, "my operation", stoppingToken);
            }
            catch (Exception ex) when (IsDatabaseNotReadyException(ex))
            {
                logger.LogDebug("Database not ready yet, skipping cycle.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in background job cycle.");
            }

            try { await timer.WaitForNextTickAsync(stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task DoWorkAsync(CancellationToken ct)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IMyService>();
        await service.DoSomethingAsync(ct);
    }

    private static bool IsDatabaseNotReadyException(Exception ex) =>
        ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
        ex.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) ||
        ex.InnerException?.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) == true ||
        ex.InnerException?.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) == true;
}
```

## SQLite & Serialization Pitfalls

### Aggregate Functions in `Select` Projections

SQLite fails EF Core translation for `Min()` / `Max()` inside `Select` projections (`SQLite Error 1: 'no such function: ef_min'`). Select placeholders, load minimal columns separately, aggregate in memory, and patch DTOs (see `ProductService.QueryProductsSummary()`):

```csharp
var dtos = await query.Select(x => new Dto { Id = x.Id, MinPrice = 0, MaxPrice = 0 }).ToListAsync(ct);
var prices = await db.Products.Select(p => new { p.ProductRootId, p.Price }).ToListAsync(ct);
var ranges = prices.GroupBy(p => p.ProductRootId)
    .ToDictionary(g => g.Key, g => (Min: g.Min(p => p.Price), Max: g.Max(p => p.Price)));

foreach (var dto in dtos)
    if (ranges.TryGetValue(dto.Id, out var r)) { dto.MinPrice = r.Min; dto.MaxPrice = r.Max; }
```

### `JsonElement` Unwrapping

`Dictionary<string, object>` properties (such as `ExtendedData`) deserialize values as `System.Text.Json.JsonElement`, not CLR primitives. Always call `.UnwrapJsonElement()` before `Convert.*` or `.ToString()`:

```csharp
// WRONG: throws InvalidCastException
Convert.ToDecimal(extendedData["Price"]);

// CORRECT: extracts underlying CLR value first
Convert.ToDecimal(extendedData["Price"].UnwrapJsonElement());
```

## Multi-Provider Migrations (SQLite & SQL Server)

`MerchelloDbContext` auto-detects Umbraco's database provider at startup. `RunMerchMigration` runs pending migrations on `UmbracoApplicationStartedNotification` once `RuntimeLevel.Run` is reached (`SqliteMigrationProvider` also enables `PRAGMA journal_mode=WAL;`).

```text
src/Merchello.Core/Data/       # Shared MerchelloDbContext and migration abstractions
src/Merchello.Core.SqlServer/  # SQL Server migrations & SqlServerMigrationProvider
src/Merchello.Core.Sqlite/     # SQLite migrations & SqliteMigrationProvider
```

Always generate migrations for both providers together using `.\scripts\add-migration.ps1`, never add migrations manually or for only one provider.

## Key Files

| File | Description |
| --- | --- |
| `src/Merchello.Core/Data/Context/MerchelloDbContext.cs` | Shared EF Core DbContext |
| `src/Merchello.Core/Shared/Services/HostedServiceRuntimeGate.cs` | Background job isolation, startup gate, and SQLite retry |
| `src/Merchello.Core/Shared/Extensions/JsonElementExtensions.cs` | `UnwrapJsonElement()` helper |
| `scripts/add-migration.ps1` | Dual-provider migration generator |
| [docs/internal/ef-core-and-migrations.md](https://github.com/YodasMyDad/Merchello/blob/main/docs/internal/ef-core-and-migrations.md) | Internal EF Core & migration architecture reference |

## Related Guides

- [Entity Relationships](entity-relationships.md)
- [Background Jobs](../background-jobs/background-jobs.md)
- [Custom Notification Handlers](../extending/notification-handlers.md)
- [Custom Order Grouping](../extending/custom-order-grouping.md)
