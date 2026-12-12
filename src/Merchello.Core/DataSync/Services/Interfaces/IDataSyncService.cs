using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.DataSync.Services.Interfaces;

public interface IDataSyncService
{
    Task<DataSyncMigrationOverviewDto> GetOverviewAsync(CancellationToken cancellationToken = default);

    List<DataSyncSourceAdapterDto> GetAdapters();

    Task<CrudResult<DataSyncSessionDto>> CreateSessionFromUploadAsync(
        CreateDataSyncUploadSessionParameters parameters,
        CancellationToken cancellationToken = default);

    Task<CrudResult<DataSyncSessionDto>> CreateSessionFromShopifyApiAsync(
        ShopifyGraphQlPullRequestDto request,
        string? requestedByUserId,
        string? requestedByUserName,
        CancellationToken cancellationToken = default);

    Task<DataSyncSessionDto?> GetSessionAsync(Guid sessionId, CancellationToken cancellationToken = default);

    Task<CrudResult<DataSyncSessionDto>> UpdateSessionAsync(
        Guid sessionId,
        UpdateDataSyncSessionDto request,
        CancellationToken cancellationToken = default);

    Task<CrudResult<DataSyncSessionDto>> PatchSessionCellsAsync(
        Guid sessionId,
        PatchDataSyncCellsDto request,
        CancellationToken cancellationToken = default);

    Task<CrudResult<DataSyncSessionDto>> ApplyAutoFixAsync(
        Guid sessionId,
        string autoFixCode,
        CancellationToken cancellationToken = default);

    Task<DataSyncGridPageDto?> GetSessionGridPageAsync(
        DataSyncGridQueryParameters parameters,
        CancellationToken cancellationToken = default);

    Task<CrudResult<DataSyncRunDto>> CommitSessionAsync(
        Guid sessionId,
        string? requestedByUserId,
        string? requestedByUserName,
        CancellationToken cancellationToken = default);

    Task<CrudResult<DataSyncRunDto>> StartExportAsync(
        StartDataSyncExportDto request,
        string? requestedByUserId,
        string? requestedByUserName,
        CancellationToken cancellationToken = default);

    Task<DataSyncRunPageDto> GetRunsAsync(
        DataSyncRunQueryParameters parameters,
        CancellationToken cancellationToken = default);

    Task<DataSyncRunDto?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default);

    Task<DataSyncIssuePageDto> GetRunIssuesAsync(
        DataSyncIssueQueryParameters parameters,
        CancellationToken cancellationToken = default);

    Task<CrudResult<DataSyncRunDto>> CancelRunAsync(Guid runId, CancellationToken cancellationToken = default);

    Task<CrudResult<DataSyncRunDto>> RevertRunAsync(Guid runId, CancellationToken cancellationToken = default);

    Task<(Stream Stream, string FileName, string ContentType)?> OpenRunArtifactAsync(
        Guid runId,
        string artifactKind,
        CancellationToken cancellationToken = default);

    Task<List<DataSyncMappingPresetDto>> GetMappingPresetsAsync(
        DataSyncEntityType? entityType,
        CancellationToken cancellationToken = default);

    Task<CrudResult<DataSyncMappingPresetDto>> SaveMappingPresetAsync(
        SaveDataSyncMappingPresetDto request,
        CancellationToken cancellationToken = default);

    Task<CrudResult<bool>> DeleteMappingPresetAsync(Guid presetId, CancellationToken cancellationToken = default);

    (byte[] Bytes, string FileName) GenerateTemplateCsv(DataSyncEntityType entityType);

    Task<(byte[] Bytes, string FileName)> GenerateTemplateCsvAsync(
        DataSyncEntityType entityType,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(GenerateTemplateCsv(entityType));

    Task<bool> TryProcessNextQueuedRunAsync(CancellationToken cancellationToken = default);

    Task<int> RecoverStaleRunsAsync(bool recoverAllRunning = false, CancellationToken cancellationToken = default);

    Task<int> CleanupExpiredAsync(CancellationToken cancellationToken = default);
}
