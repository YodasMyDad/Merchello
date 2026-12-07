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
}
