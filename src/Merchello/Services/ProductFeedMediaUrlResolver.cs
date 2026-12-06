using Merchello.Core.ProductFeeds.Services.Interfaces;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Services;

namespace Merchello.Services;

public class ProductFeedMediaUrlResolver(
    IMediaService mediaService,
    MediaUrlGeneratorCollection mediaUrlGenerators) : IProductFeedMediaUrlResolver
{
    private readonly Dictionary<Guid, string?> _resolvedMediaCache = new();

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
