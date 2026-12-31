using Merchello.Core.DataSync.Services.Interfaces;

namespace Merchello.Tests.DataSync;

/// <summary>
/// The real file service, with code that runs when a file is opened. The code gets the real way to open it, and can
/// return null for a file that is not on this server.
/// </summary>
internal sealed class HookedArtifactService(IDataSyncArtifactService inner, Func<Func<Task<Stream?>>, Task<Stream?>> onOpen)
    : IDataSyncArtifactService
{
    public Task<(string FileName, string FilePath, long FileSizeBytes)> SaveSessionArtifactAsync(
        string originalFileName, Stream content, int maxBytes, CancellationToken cancellationToken = default) =>
        inner.SaveSessionArtifactAsync(originalFileName, content, maxBytes, cancellationToken);

    public Task<(string FileName, string FilePath, Stream Stream)> CreateArtifactAsync(
        string subFolder, string suggestedFileName, CancellationToken cancellationToken = default) =>
        inner.CreateArtifactAsync(subFolder, suggestedFileName, cancellationToken);

    public Task<Stream?> OpenReadAsync(string? filePath, CancellationToken cancellationToken = default) =>
        onOpen(() => inner.OpenReadAsync(filePath, cancellationToken));

    public Task DeleteIfExistsAsync(string? filePath, CancellationToken cancellationToken = default) =>
        inner.DeleteIfExistsAsync(filePath, cancellationToken);

    public Task<bool> TryDeleteAsync(string? filePath, CancellationToken cancellationToken = default) =>
        inner.TryDeleteAsync(filePath, cancellationToken);
}
