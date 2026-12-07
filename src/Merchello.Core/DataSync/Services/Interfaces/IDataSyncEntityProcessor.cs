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

    async Task<(int ItemCount, int RowCount)> ExportStreamAsync(
        StartDataSyncExportDto request,
        Stream outputStream,
        IDataSyncCsvEngine csvEngine,
        CancellationToken cancellationToken = default)
    {
        var (itemCount, headers, rows) = await ExportAsync(request, cancellationToken);
        await csvEngine.WriteCsvAsync(
            outputStream,
            headers,
            rows.Select(r => (IReadOnlyDictionary<string, string?>)r),
            sanitizeFormulas: true,
            cancellationToken);
        return (itemCount, rows.Count);
    }
}
