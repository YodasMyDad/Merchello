using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Adapters.Interfaces;

public interface IImportSourceAdapter
{
    string Alias { get; }
    string DisplayName { get; }
    string Description { get; }
    IReadOnlyList<DataSyncEntityType> SupportedEntities { get; }
    bool SupportsApiPull { get; }
    bool SupportsExport { get; }

    bool CanDetect(
        IReadOnlyList<string> headers,
        out DataSyncEntityType? detectedEntityType,
        out double confidence);

    List<DataSyncColumnMappingDto> SuggestMappings(
        DataSyncEntityType entityType,
        IReadOnlyList<string> headers,
        IReadOnlyList<DataSyncTableRow> sampleRows);

    Task<DataSyncTableDocument?> PullFromApiAsync(
        ShopifyGraphQlPullRequestDto request,
        CancellationToken cancellationToken = default);
}
