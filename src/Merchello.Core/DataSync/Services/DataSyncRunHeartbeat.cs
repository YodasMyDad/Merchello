using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Shared.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.DataSync.Services;

/// <summary>
/// Shows other servers that a run is still alive, and stops the run once another server has ended it.
/// </summary>
/// <remarks>
/// <para>
/// The sign of life is <see cref="DataSyncRun.CompletedAtUtc"/> while the run is still running, in the database's own
/// time so that two servers with different clocks agree. A run without a recent one is marked as failed and is never
/// started again.
/// </para>
/// <para>
/// Only the stored status says that a run is lost. A failed write does not: on SQLite, one long batch of this same run
/// keeps the database locked. A server that was paused for so long that its run was ended finds out in
/// <see cref="EnsureStillRunningAsync"/>, before it saves the next batch.
/// </para>
/// <para>
/// <c>ProductSyncRunHeartbeat</c> does the same for the runs of the older product sync.
/// </para>
/// </remarks>
internal class DataSyncRunHeartbeat : IAsyncDisposable
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(15);

    private readonly IEFCoreScopeProvider<MerchelloDbContext> _scopeProvider;
    private readonly Guid _runId;
    private readonly TimeSpan _interval;
    private readonly CancellationTokenSource _run;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public DataSyncRunHeartbeat(
        IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
        Guid runId,
        TimeSpan interval,
        CancellationTokenSource run,
        ILogger logger)
    {
        _scopeProvider = scopeProvider;
        _runId = runId;
        _interval = interval;
        _run = run;
        _logger = logger;
        _loop = HostedServiceRuntimeGate.RunIsolatedAsync(RunAsync, _stop.Token);
    }

    /// <summary>
    /// Another server ended the run, so this one must not change its status any more.
    /// </summary>
    public bool IsLost { get; private set; }

    /// <summary>
    /// Call this before each batch. Throws when the run was cancelled or is no longer this server's to continue. Only the
    /// stored run says that: if it cannot be read now, the import goes on, and the next batch asks again.
    /// </summary>
    public async Task EnsureStillRunningAsync(CancellationToken ct)
    {
        bool isRunning;
        bool isCancelRequested;
        try
        {
            using var scope = _scopeProvider.CreateScope();
            (isRunning, isCancelRequested) = await scope.ExecuteWithContextAsync(db => ReadAsync(db, _runId, ct));
            scope.Complete();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not check that sync run {RunId} is still running here. It goes on.", _runId);
            return;
        }

        if (!isRunning)
        {
            await StopLostRunAsync();
            throw new OperationCanceledException(_run.Token);
        }

        if (isCancelRequested)
        {
            // The request may have been made on another server, or here before the run could be cancelled directly
            await _run.CancelAsync();
            throw new OperationCanceledException(_run.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try
        {
            await _loop;
        }
        catch (OperationCanceledException)
        {
            // Expected when the run ends.
        }

        _stop.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_interval);
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                var (isRunning, isCancelRequested) = await WriteAsync(ct);
                if (!isRunning)
                {
                    await StopLostRunAsync();
                    return;
                }

                if (isCancelRequested)
                {
                    // Keep showing signs of life: the run may need a while to stop.
                    await _run.CancelAsync();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Could not record that sync run {RunId} is alive. Trying again.", _runId);
            }
        }
    }

    private async Task StopLostRunAsync()
    {
        if (!IsLost)
        {
            IsLost = true;
            _logger.LogWarning("Sync run {RunId} was ended by another server. Stopping it here.", _runId);
        }

        await _run.CancelAsync();
    }

    private async Task<(bool IsRunning, bool IsCancelRequested)> WriteAsync(CancellationToken ct)
    {
        using var scope = _scopeProvider.CreateScope();
        var state = await scope.ExecuteWriteWithContextAsync(db => BeatAsync(db, _runId, ct));
        scope.Complete();
        return state;
    }

    [CrossStoreQuery("Reads the status of the run that this server is busy with.")]
    protected virtual async Task<(bool IsRunning, bool IsCancelRequested)> ReadAsync(MerchelloDbContext db, Guid id, CancellationToken ct)
    {
        var state = await db.DataSyncRuns
            .Where(r => r.Id == id && r.Status == DataSyncRunStatus.Running)
            .Select(r => new { r.CancelRequested })
            .FirstOrDefaultAsync(ct);
        return (state != null, state?.CancelRequested == true);
    }

    protected virtual async Task<(bool IsRunning, bool IsCancelRequested)> BeatAsync(MerchelloDbContext db, Guid id, CancellationToken ct)
    {
        var updated = await db.DataSyncRuns
            .Where(r => r.Id == id && r.Status == DataSyncRunStatus.Running)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.CompletedAtUtc, _ => DateTime.UtcNow), ct);
        return updated == 0
            ? (false, false)
            : (true, await db.DataSyncRuns.AnyAsync(r => r.Id == id && r.CancelRequested, ct));
    }
}
