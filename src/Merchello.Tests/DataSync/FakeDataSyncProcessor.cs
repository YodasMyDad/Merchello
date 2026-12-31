using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;

namespace Merchello.Tests.DataSync;

/// <summary>
/// Runs the given code as the import or export of customers.
/// </summary>
internal sealed class FakeDataSyncProcessor(
    Func<DataSyncProcessingContext, Task<DataSyncProcessingResult>>? import = null,
    Func<CancellationToken, Task>? export = null) : IDataSyncEntityProcessor
{
    public DataSyncEntityType EntityType => DataSyncEntityType.Customers;

    public Task<DataSyncProcessingResult> ImportAsync(DataSyncProcessingContext context) =>
        import?.Invoke(context) ?? Task.FromResult(new DataSyncProcessingResult());

    public async Task<(int ItemCount, IReadOnlyList<string> Headers, List<Dictionary<string, string?>> Rows)> ExportAsync(
        StartDataSyncExportDto request,
        CancellationToken cancellationToken = default)
    {
        await (export?.Invoke(cancellationToken) ?? Task.CompletedTask);
        return (1, ["Email"], [new Dictionary<string, string?> { ["Email"] = "someone@example.com" }]);
    }

    /// <summary>
    /// Writes the file also after a cancellation, like a processor that had just finished.
    /// </summary>
    public async Task<(int ItemCount, int RowCount)> ExportStreamAsync(
        StartDataSyncExportDto request,
        Stream outputStream,
        IDataSyncCsvEngine csvEngine,
        CancellationToken cancellationToken = default)
    {
        await (export?.Invoke(cancellationToken) ?? Task.CompletedTask);
        await outputStream.WriteAsync("Email\nsomeone@example.com\n"u8.ToArray(), CancellationToken.None);
        return (1, 1);
    }
}
