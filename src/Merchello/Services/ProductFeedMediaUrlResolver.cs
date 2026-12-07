using Merchello.Core.ProductFeeds.Services.Interfaces;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Services;

namespace Merchello.Services;

public class ProductFeedMediaUrlResolver(
    IMediaService mediaService,
    MediaUrlGeneratorCollection mediaUrlGenerators) : IProductFeedMediaUrlResolver
{
    private const int MediaBatchChunkSize = 200;
    private const int MaxCacheEntries = 50_000;
    private readonly Dictionary<Guid, string?> _resolvedMediaCache = new();

    public void PreloadMediaUrls(IEnumerable<string> imageReferences)
    {
        if (imageReferences == null)
        {
            return;
        }

        if (_resolvedMediaCache.Count > MaxCacheEntries)
        {
            _resolvedMediaCache.Clear();
        }

        HashSet<Guid> uncachedKeys = [];
        foreach (var raw in imageReferences)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var value = raw.Trim();
            if (value.StartsWith('/') || value.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (Guid.TryParse(value, out var mediaKey) &&
                mediaKey != Guid.Empty &&
                !_resolvedMediaCache.ContainsKey(mediaKey))
            {
                uncachedKeys.Add(mediaKey);
            }
        }

        if (uncachedKeys.Count == 0)
        {
            return;
        }

        foreach (var chunk in uncachedKeys.Chunk(MediaBatchChunkSize))
        {
            var mediaItems = mediaService.GetByIds(chunk);
            var foundKeys = new HashSet<Guid>();

            foreach (var media in mediaItems)
            {
                foundKeys.Add(media.Key);
                var resolved = mediaUrlGenerators.TryGetMediaPath(
                        media.ContentType.Alias,
                        media.GetValue<string>("umbracoFile"),
                        out var mediaPath)
                    ? mediaPath
                    : null;

                _resolvedMediaCache[media.Key] = resolved;
            }

            foreach (var key in chunk)
            {
                if (!foundKeys.Contains(key))
                {
                    _resolvedMediaCache[key] = null;
                }
            }
        }
    }

    public string? ResolveMediaUrl(string? imageReference)
    {
        if (string.IsNullOrWhiteSpace(imageReference))
        {
            return null;
        }

        var value = imageReference.Trim();
        if (value.StartsWith('/') || value.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        if (!Guid.TryParse(value, out var mediaKey))
        {
            return null;
        }

        if (_resolvedMediaCache.TryGetValue(mediaKey, out var cached))
        {
            return cached;
        }

        if (_resolvedMediaCache.Count > MaxCacheEntries)
        {
            _resolvedMediaCache.Clear();
        }

        var media = mediaService.GetById(mediaKey);
        if (media == null)
        {
            _resolvedMediaCache[mediaKey] = null;
            return null;
        }

        var resolved = mediaUrlGenerators.TryGetMediaPath(
                media.ContentType.Alias,
                media.GetValue<string>("umbracoFile"),
                out var mediaPath)
            ? mediaPath
            : null;

        _resolvedMediaCache[mediaKey] = resolved;
        return resolved;
    }
}
