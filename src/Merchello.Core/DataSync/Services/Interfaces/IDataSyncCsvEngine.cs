using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Interfaces;

public interface IDataSyncCsvEngine
{
    Task<DataSyncTableDocument> ParseAndInspectAsync(
        Stream stream,
        DataSyncImportOptionsDto? options = null,
        IReadOnlyList<DataSyncCellOverrideDto>? overrides = null,
        CancellationToken cancellationToken = default);

    DataSyncTableDocument ParseAndInspectBytes(
        byte[] bytes,
        DataSyncImportOptionsDto? options = null,
        IReadOnlyList<DataSyncCellOverrideDto>? overrides = null);

    string RepairMojibake(string input, out int replacements);

    string CleanInvisibleUnicode(string input, out int replacements);

    string NormalizeOptionValue(string value);

    Task WriteCsvAsync(
        Stream output,
        IReadOnlyList<string> headers,
        IEnumerable<IReadOnlyDictionary<string, string?>> rows,
        bool sanitizeFormulas = true,
        CancellationToken cancellationToken = default);

    Task<int> WriteCsvAsync(
        Stream output,
        IReadOnlyList<string> headers,
        IAsyncEnumerable<IReadOnlyDictionary<string, string?>> rows,
        bool sanitizeFormulas = true,
        CancellationToken cancellationToken = default);

    string FormatCsvCell(string? value, bool sanitizeFormulas = true);
}
