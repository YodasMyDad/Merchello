namespace Merchello.Core.DataSync.Services.Interfaces;

public interface IDataSyncQueueSignal
{
    void Signal(Guid runId);
    Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
    CancellationTokenSource RegisterActiveRun(Guid runId, CancellationToken hostStoppingToken);
    void RequestCancel(Guid runId);
    void UnregisterActiveRun(Guid runId);
}
