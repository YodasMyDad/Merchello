using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Interfaces;

public interface IDataSyncArtifactService
{
    Task<(string FileName, string FilePath, long FileSizeBytes)> SaveSessionArtifactAsync(
        string originalFileName,
        Stream content,
        int maxBytes,
        CancellationToken cancellationToken = default);

    Task<(string FileName, string FilePath, Stream Stream)> CreateArtifactAsync(
        string subFolder,
        string suggestedFileName,
        CancellationToken cancellationToken = default);

    Task<Stream?> OpenReadAsync(string? filePath, CancellationToken cancellationToken = default);

    Task DeleteIfExistsAsync(string? filePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a file. Returns false when it is still on this server, for example because another program has it open.
    /// A file that is not on this server counts as deleted here.
    /// </summary>
    async Task<bool> TryDeleteAsync(string? filePath, CancellationToken cancellationToken = default)
    {
        await DeleteIfExistsAsync(filePath, cancellationToken);
        return true;
    }

    /// <summary>
    /// Whether the path is in the DataSync folder of this server. Another server can keep its files in another folder.
    /// </summary>
    bool IsInStorageFolder(string filePath) => true;

    /// <summary>
    /// Every DataSync file on this server, whether or not a session or run still uses it.
    /// </summary>
    IReadOnlyList<DataSyncArtifactFile> GetLocalFiles() => [];
}
