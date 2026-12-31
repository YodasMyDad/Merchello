using Merchello.Core.Data;
using Merchello.Core.Reviews.Helpers;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.IO;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Umbraco.Extensions;
using UmbracoConstants = Umbraco.Cms.Core.Constants;

namespace Merchello.Core.Reviews.Services;

/// <inheritdoc />
public class ImportedReviewPhotoService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IReviewPhotoService photoService,
    IMediaService mediaService,
    MediaFileManager mediaFileManager,
    MediaUrlGeneratorCollection mediaUrlGenerators,
    IKeyValueService keyValueService,
    ILogger<ImportedReviewPhotoService> logger) : IImportedReviewPhotoService
{
    internal const string DoneKey = "Merchello.Reviews.ImportedPhotosWithoutHiddenData.v1";
    private const string Done = "done";
    private const int BatchSize = 500;

    /// <inheritdoc />
    public async Task<int> RemoveHiddenDataOnceAsync(CancellationToken cancellationToken = default)
    {
        if (await RetryAsync(() => Task.FromResult(keyValueService.GetValue(DoneKey) == Done), "Read", cancellationToken))
        {
            return 0;
        }

        var changed = 0;
        var isComplete = true;
        foreach (var mediaKey in await GetMediaKeysAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                changed += await RemoveHiddenDataAsync(mediaKey, cancellationToken) ? 1 : 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                isComplete = false;
                logger.LogWarning(ex, "The hidden data could not be taken out of the imported review photo {MediaKey}. It is tried again later.", mediaKey);
            }
        }

        if (isComplete)
        {
            await RetryAsync(
                () =>
                {
                    keyValueService.SetValue(DoneKey, Done);
                    return Task.FromResult(true);
                },
                "Write",
                cancellationToken);
        }

        return changed;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<Guid>> DeleteAsync(IReadOnlyCollection<Guid> mediaKeys, CancellationToken cancellationToken = default)
    {
        List<Guid> failed = [];
        foreach (var mediaKey in mediaKeys.Distinct())
        {
            try
            {
                if (!await IsShownAsync(mediaKey, cancellationToken) &&
                    mediaService.GetById(mediaKey) is { } media &&
                    !mediaService.Delete(media).Success)
                {
                    failed.Add(mediaKey);
                    logger.LogWarning("The media library refused to delete the imported review photo {MediaKey}.", mediaKey);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed.Add(mediaKey);
                logger.LogWarning(ex, "The imported review photo {MediaKey} could not be deleted.", mediaKey);
            }
        }

        return failed;
    }

    private async Task<bool> RemoveHiddenDataAsync(Guid mediaKey, CancellationToken cancellationToken)
    {
        if (mediaService.GetById(mediaKey) is not { } media ||
            !media.TryGetMediaPath(UmbracoConstants.Conventions.Media.File, mediaUrlGenerators, out var url) ||
            string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var files = mediaFileManager.FileSystem;
        var path = files.GetRelativePath(url);
        if (!files.FileExists(path))
        {
            return false;
        }

        byte[] photo;
        await using (var stored = files.OpenFile(path))
        {
            using var copy = new MemoryStream();
            await stored.CopyToAsync(copy, cancellationToken);
            photo = copy.ToArray();
        }

        // Null: a kind of picture without such data, or not a picture that can be read
        if (PhotoMetadata.Remove(photo, Path.GetExtension(path)) is not { } clean || clean.AsSpan().SequenceEqual(photo))
        {
            return false;
        }

        using var content = new MemoryStream(clean, writable: false);
        files.AddFile(path, content, overrideIfExists: true);
        return true;
    }

    [CrossStoreQuery("The photos in the reviews of every store are cleaned once. Only their media keys are used.")]
    private async Task<HashSet<Guid>> GetMediaKeysAsync(CancellationToken cancellationToken)
    {
        HashSet<Guid> mediaKeys = [];
        var lastReviewId = Guid.Empty;
        while (true)
        {
            var batch = await RetryAsync(
                async () =>
                {
                    using var scope = efCoreScopeProvider.CreateScope();
                    var rows = await scope.ExecuteWithContextAsync(async db =>
                        await db.ProductReviews
                            .AsNoTracking()
                            .Where(r => r.Id.CompareTo(lastReviewId) > 0 && r.PhotosJson != null && r.PhotosJson != string.Empty)
                            .OrderBy(r => r.Id)
                            .Select(r => new { r.Id, r.PhotosJson })
                            .Take(BatchSize)
                            .ToListAsync(cancellationToken));
                    scope.Complete();
                    return rows;
                },
                "Find",
                cancellationToken);
            mediaKeys.UnionWith(batch
                .SelectMany(r => photoService.ParsePhotosJson(r.PhotosJson))
                .Where(p => p.MediaKey is { } key && key != Guid.Empty)
                .Select(p => p.MediaKey!.Value));
            if (batch.Count < BatchSize)
            {
                return mediaKeys;
            }

            lastReviewId = batch[^1].Id;
        }
    }

    [CrossStoreQuery("A photo that a review of another store shows must stay. Only whether there is one is returned.")]
    private async Task<bool> IsShownAsync(Guid mediaKey, CancellationToken cancellationToken)
    {
        var key = mediaKey.ToString();
        using var scope = efCoreScopeProvider.CreateScope();
        var isShown = await scope.ExecuteWithContextAsync(async db =>
            await db.ProductReviews.AnyAsync(r => r.PhotosJson != null && r.PhotosJson.Contains(key), cancellationToken));
        scope.Complete();
        return isShown;
    }

    private Task<T> RetryAsync<T>(Func<Task<T>> operation, string name, CancellationToken cancellationToken) =>
        HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(operation, logger, $"{name}ImportedReviewPhotos", cancellationToken);
}
