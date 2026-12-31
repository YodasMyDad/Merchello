using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Parameters;

public class PlanDataSyncImportParameters
{
    public required DataSyncTableDocument Document { get; init; }
    public required IReadOnlyDictionary<string, string> TargetToSourceMap { get; init; }
    public required DataSyncImportOptionsDto Options { get; init; }
}
