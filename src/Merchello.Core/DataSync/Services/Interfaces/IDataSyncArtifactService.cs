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
}
