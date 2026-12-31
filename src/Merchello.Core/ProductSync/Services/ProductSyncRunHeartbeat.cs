using Merchello.Core.Data;
using Merchello.Core.DataSync.Services;
using Merchello.Core.ProductSync.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.ProductSync.Services;

/// <summary>
/// The rules of <see cref="DataSyncRunHeartbeat"/> for the runs of the older product sync. Nobody can cancel those.
/// </summary>
internal sealed class ProductSyncRunHeartbeat(
    IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
    Guid runId,
    TimeSpan interval,
    CancellationTokenSource run,
    ILogger logger) : DataSyncRunHeartbeat(scopeProvider, runId, interval, run, logger)
{
    [CrossStoreQuery("Reads the status of the run that this server is busy with.")]
    protected override async Task<(bool IsRunning, bool IsCancelRequested)> ReadAsync(MerchelloDbContext db, Guid id, CancellationToken ct) =>
        (await db.ProductSyncRuns.AnyAsync(r => r.Id == id && r.Status == ProductSyncRunStatus.Running, ct), false);

    [CrossStoreQuery("Writes the sign of life of the run that this server is busy with.")]
    protected override async Task<(bool IsRunning, bool IsCancelRequested)> BeatAsync(MerchelloDbContext db, Guid id, CancellationToken ct) =>
        (await db.ProductSyncRuns
            .Where(r => r.Id == id && r.Status == ProductSyncRunStatus.Running)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.CompletedAtUtc, _ => DateTime.UtcNow), ct) == 1, false);
}
