using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;

namespace Merchello.Tests.DataSync;

/// <summary>
/// A real processor that runs <paramref name="afterFirstBatch"/> between its first and its second batch.
/// </summary>
internal sealed class HookedDataSyncProcessor(IDataSyncEntityProcessor inner, Func<Task> afterFirstBatch) : IDataSyncEntityProcessor
{
    private bool _hasRun;

    public DataSyncEntityType EntityType => inner.EntityType;

    public Task<DataSyncProcessingResult> ImportAsync(DataSyncProcessingContext context) =>
        inner.ImportAsync(new DataSyncProcessingContext
        {
            Run = context.Run,
            Document = context.Document,
            TargetToSourceMap = context.TargetToSourceMap,
            Options = context.Options,
            Plan = context.Plan,
            CancellationToken = context.CancellationToken,
            ReportProgressAsync = async (update, ct) =>
            {
                if (!_hasRun)
                {
                    _hasRun = true;
                    await afterFirstBatch();
                }

                if (context.ReportProgressAsync != null)
                {
                    await context.ReportProgressAsync(update, ct);
                }
            }
        });

    public Task<(int ItemCount, IReadOnlyList<string> Headers, List<Dictionary<string, string?>> Rows)> ExportAsync(
        StartDataSyncExportDto request,
        CancellationToken cancellationToken = default) =>
        inner.ExportAsync(request, cancellationToken);

    public Task<(int ItemCount, int RowCount)> ExportStreamAsync(
        StartDataSyncExportDto request,
        Stream outputStream,
        IDataSyncCsvEngine csvEngine,
        CancellationToken cancellationToken = default) =>
        inner.ExportStreamAsync(request, outputStream, csvEngine, cancellationToken);
}
