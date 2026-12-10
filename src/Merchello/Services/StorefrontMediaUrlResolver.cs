using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.PublishedCache;
using Umbraco.Cms.Core.Services;
using Umbraco.Extensions;

namespace Merchello.Services;

/// <summary>
/// Resolves storefront product image references (direct URLs or Umbraco Media GUID keys)
/// to safe browser-loadable URLs without throwing on missing media.
/// </summary>
internal static class StorefrontMediaUrlResolver
{
    public static string? Resolve(
        string? rawImage,
        IPublishedMediaCache? mediaCache = null,
        IMediaService? mediaService = null,
        MediaUrlGeneratorCollection? mediaUrlGenerators = null,
        int? width = null,
        int? height = null)
    {
        if (string.IsNullOrWhiteSpace(rawImage))
        {
            return null;
        }

        var trimmed = rawImage.Trim();

        if (trimmed.Contains('\\'))
        {
            return null;
        }

        if (trimmed.StartsWith('/') && !trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return trimmed;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return uri.AbsoluteUri;
        }

        if (!Guid.TryParse(trimmed, out var mediaKey))
        {
            return null;
        }

        if (mediaCache != null)
        {
            var published = mediaCache.GetById(mediaKey);
            if (published != null)
            {
                var url = width.HasValue || height.HasValue
                    ? published.GetCropUrl(width: width, height: height)
                    : published.MediaUrl();
                if (!string.IsNullOrWhiteSpace(url))
                {
                    return url;
                }
            }
        }

        if (mediaService != null && mediaUrlGenerators != null)
        {
            var media = mediaService.GetById(mediaKey);
            if (media != null &&
                media.TryGetMediaPath("umbracoFile", mediaUrlGenerators, out var mediaPath) &&
                !string.IsNullOrWhiteSpace(mediaPath))
            {
                return mediaPath;
            }
        }

        return null;
    }

    public static string? ResolveFirst(
        IEnumerable<string>? rawImages,
        IPublishedMediaCache? mediaCache = null,
        IMediaService? mediaService = null,
        MediaUrlGeneratorCollection? mediaUrlGenerators = null,
        int? width = null,
        int? height = null)
    {
        if (rawImages == null)
        {
            return null;
        }

        foreach (var raw in rawImages)
        {
            var resolved = Resolve(raw, mediaCache, mediaService, mediaUrlGenerators, width, height);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return resolved;
            }
        }

        return null;
    }
}
