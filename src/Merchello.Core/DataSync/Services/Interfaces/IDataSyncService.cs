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

    /// <summary>
    /// Starts the import. An implementation without this method never clears values.
    /// </summary>
    Task<CrudResult<DataSyncRunDto>> CommitSessionAsync(
        CommitDataSyncSessionParameters parameters,
        CancellationToken cancellationToken = default) =>
        CommitSessionAsync(parameters.SessionId, parameters.RequestedByUserId, parameters.RequestedByUserName, cancellationToken);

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

    /// <summary>
    /// Marks runs without a recent sign of life as failed. A run is never started again.
    /// </summary>
    /// <param name="recoverAllRunning">
    /// Also ends runs that are still alive. Use it only when no server is running one.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<int> RecoverStaleRunsAsync(bool recoverAllRunning = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes expired sessions, runs and files, and values from customers' files that older versions stored.
    /// </summary>
    Task<int> CleanupExpiredAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the files on this server that no session or run uses. Every server runs it, because each can have its own
    /// disk. It also deletes files that could not be deleted earlier, for example because they were open.
    /// </summary>
    Task<int> DeleteUnusedLocalFilesAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
}
