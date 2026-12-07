using Merchello.Core.DataSync.Services.Parameters;

namespace Merchello.Core.DataSync.Services.Interfaces;

public interface IDataSyncMediaService
{
    int EnsureProductFolder(string handle, Dictionary<string, int> folderCache);

    Task<Guid?> ImportImageAsync(
        DataSyncImportImageParameters parameters,
        CancellationToken cancellationToken = default);

    Task<(string SanitizedHtml, int LocalizedCount)> SanitizeAndLocalizeHtmlAsync(
        DataSyncLocalizeHtmlParameters parameters,
        CancellationToken cancellationToken = default);

    string? ResolveMediaPublicUrl(string? imageReference, string? websiteBaseUrl);
}
