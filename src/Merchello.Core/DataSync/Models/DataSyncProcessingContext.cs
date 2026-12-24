using Merchello.Core.DataSync.Dtos;

namespace Merchello.Core.DataSync.Models;

public class DataSyncProcessingContext
{
    public required DataSyncRun Run { get; init; }
    public required DataSyncTableDocument Document { get; init; }
    public required IReadOnlyDictionary<string, string> TargetToSourceMap { get; init; }
    public required DataSyncImportOptionsDto Options { get; init; }
    public Func<DataSyncProgressUpdate, CancellationToken, Task>? ReportProgressAsync { get; init; }
    public CancellationToken CancellationToken { get; init; }

    /// <summary>
    /// Collects the values that the file clears, and says whether that was confirmed.
    /// </summary>
    public DataSyncImportPlan Plan { get; init; } = new();

    /// <summary>
    /// Incrementally accumulated run records populated by processors as batches commit,
    /// allowing <see cref="Services.DataSyncService"/> to flush rollback metadata even if
    /// the run is cancelled or throws mid-execution.
    /// </summary>
    public List<DataSyncRunRecord> SharedRecords { get; } = [];
}
