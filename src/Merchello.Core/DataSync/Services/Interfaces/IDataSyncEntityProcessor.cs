using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Interfaces;

public interface IDataSyncEntityProcessor
{
    DataSyncEntityType EntityType { get; }

    Task<DataSyncProcessingResult> ImportAsync(DataSyncProcessingContext context);

    Task<(int ItemCount, IReadOnlyList<string> Headers, List<Dictionary<string, string?>> Rows)> ExportAsync(
        StartDataSyncExportDto request,
        CancellationToken cancellationToken = default);
}
