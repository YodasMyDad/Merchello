using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Parameters;

namespace Merchello.Core.DataSync.Services.Interfaces;

/// <summary>
/// Implemented by entity processors that can tell, without writing anything, what an import does to existing records.
/// </summary>
public interface IDataSyncImportPlanner
{
    DataSyncEntityType EntityType { get; }

    Task<DataSyncImportPlan> PlanImportAsync(PlanDataSyncImportParameters parameters, CancellationToken cancellationToken = default);
}
