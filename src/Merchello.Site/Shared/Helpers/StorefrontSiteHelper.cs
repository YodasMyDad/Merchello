using Merchello.Core;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.PublishedCache;
using Umbraco.Cms.Web.Common;
using Umbraco.Extensions;

namespace Merchello.Site.Shared.Helpers;

/// <summary>
/// Multi-store URL and Umbraco site-root resolution helpers for the storefront sample site.
/// Keeps single-store URLs ("/", "/basket", "/checkout", "/{slug}") clean while scoping
/// multi-store path-prefix storefronts ("/uk", "/uk/basket", "/uk/checkout", "/uk/{slug}").
/// </summary>
public static class StorefrontSiteHelper
{
    public static IPublishedContent? ResolveSiteRoot(
        HttpContext? httpContext,
        UmbracoHelper umbraco,
        IPublishedContent? currentContent = null)
    {
        var roots = umbraco.ContentAtRoot().ToList();
        if (currentContent != null &&
            currentContent.Id > 0 &&
            currentContent.Root() is { } contentRoot &&
            roots.Any(r => r.Key == contentRoot.Key))
        {
            return contentRoot;
        }

        if (roots.Count <= 1)
        {
            return roots.FirstOrDefault();
        }

        if (httpContext != null &&
            httpContext.Items.TryGetValue(Merchello.Core.Constants.MultiStore.StoreUmbracoRootKeyHttpContextItemKey, out var rootObj) &&
            rootObj is Guid rootKey &&
            rootKey != Guid.Empty)
        {
            var byKey = roots.FirstOrDefault(r => r.Key == rootKey);
            if (byKey != null)
            {
                return byKey;
            }
        }

        var pathPrefix = GetStorePathPrefix(httpContext, siteRoot: null);
        if (!string.IsNullOrEmpty(pathPrefix))
        {
            var byUrl = roots.FirstOrDefault(r =>
            {
                var url = (r.Url() ?? string.Empty).TrimEnd('/');
                return url.Equals(pathPrefix, StringComparison.OrdinalIgnoreCase);
            });
            if (byUrl != null)
            {
                return byUrl;
            }
        }

        return roots.FirstOrDefault();
    }

    public static string GetStorePathPrefix(HttpContext? httpContext, IPublishedContent? siteRoot = null)
    {
        if (httpContext != null &&
            httpContext.Items.TryGetValue(Merchello.Core.Constants.MultiStore.StorePathPrefixHttpContextItemKey, out var rawPrefix) &&
            rawPrefix is string stashed &&
            !string.IsNullOrWhiteSpace(stashed))
        {
            return NormalizePathPrefix(stashed);
        }

        if (siteRoot != null)
        {
            var rootUrl = siteRoot.Url();
            if (!string.IsNullOrWhiteSpace(rootUrl) && rootUrl.StartsWith('/'))
            {
                return NormalizePathPrefix(rootUrl);
            }
        }

        return string.Empty;
    }

    public static string ResolveHomeUrl(HttpContext? httpContext, IPublishedContent? siteRoot)
    {
        var prefix = GetStorePathPrefix(httpContext, siteRoot);
        if (!string.IsNullOrEmpty(prefix))
        {
            return prefix;
        }

        if (siteRoot != null)
        {
            var rootUrl = siteRoot.Url();
            if (!string.IsNullOrWhiteSpace(rootUrl) && rootUrl.StartsWith('/'))
            {
                return rootUrl.TrimEnd('/') is { Length: > 0 } trimmed ? trimmed : "/";
            }
        }

        return "/";
    }

    public static string ResolveBasketUrl(
        HttpContext? httpContext,
        IPublishedContent? siteRoot,
        IStoreContext? storeContext = null)
    {
        var basketNode = siteRoot?.Children()?.FirstOrDefault(x => x.ContentType.Alias == "basket");
        if (basketNode != null)
        {
            var nodeUrl = basketNode.Url();
            if (!string.IsNullOrWhiteSpace(nodeUrl))
            {
                return nodeUrl.TrimEnd('/');
            }
        }

        var prefix = GetStorePathPrefix(httpContext, siteRoot);
        if (string.IsNullOrEmpty(prefix))
        {
            if (storeContext is { IsMultiStoreActive: true, IsDefaultStore: false } &&
                !string.IsNullOrWhiteSpace(storeContext.CurrentStoreKey))
            {
                return $"/basket?storeId={Uri.EscapeDataString(storeContext.CurrentStoreKey)}";
            }

            return "/basket";
        }

        // If the active site root doesn't have its own Basket child page, fall back to root /basket?storeId={key}
        // so navigation never 404s when developers add a second root without duplicating the Basket node.
        if (siteRoot != null &&
            storeContext != null &&
            !string.IsNullOrWhiteSpace(storeContext.CurrentStoreKey))
        {
            return $"/basket?storeId={Uri.EscapeDataString(storeContext.CurrentStoreKey)}";
        }

        return $"{prefix}/basket";
    }

    public static string ResolveCheckoutUrl(HttpContext? httpContext, IPublishedContent? siteRoot = null)
    {
        var prefix = GetStorePathPrefix(httpContext, siteRoot);
        return string.IsNullOrEmpty(prefix) ? "/checkout" : $"{prefix}/checkout";
    }

    public static string BuildProductUrl(string? pathPrefix, string? rootUrl, string? variantUrl = null)
    {
        if (string.IsNullOrWhiteSpace(rootUrl))
        {
            return "/";
        }

        var prefix = NormalizePathPrefix(pathPrefix);
        var cleanRoot = rootUrl.Trim('/');
        var cleanVariant = variantUrl?.Trim('/');
        var slugPath = !string.IsNullOrEmpty(cleanVariant)
            ? $"/{cleanRoot}/{cleanVariant}"
            : $"/{cleanRoot}";

        return string.IsNullOrEmpty(prefix) ? slugPath : $"{prefix}{slugPath}";
    }

    public static string NormalizePathPrefix(string? pathPrefix)
    {
        if (string.IsNullOrWhiteSpace(pathPrefix))
        {
            return string.Empty;
        }

        var trimmed = pathPrefix.Trim().Trim('/');
        return string.IsNullOrEmpty(trimmed) ? string.Empty : "/" + trimmed;
    }

    public static bool IsValidCssHexColor(string? value) =>
        ProductInputValidation.IsValidCssHexColor(value);

    public static string SanitizeCssHexColor(string? value, string fallback = ProductInputValidation.DefaultFallbackHexColor) =>
        ProductInputValidation.SanitizeCssHexColor(value, fallback);

    public static string? ResolveMediaOrSafeUrl(
        string? rawValue,
        IPublishedMediaCache? mediaCache,
        int? cropWidth = 1200)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return null;
        }

        var trimmed = rawValue.Trim();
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

        if (mediaCache != null && Guid.TryParse(trimmed, out var mediaKey))
        {
            var media = mediaCache.GetById(mediaKey);
            if (media != null)
            {
                var url = cropWidth.HasValue
                    ? media.GetCropUrl(width: cropWidth.Value)
                    : media.MediaUrl();
                if (!string.IsNullOrWhiteSpace(url))
                {
                    return url;
                }

                var fallbackMediaUrl = media.MediaUrl();
                if (!string.IsNullOrWhiteSpace(fallbackMediaUrl))
                {
                    return fallbackMediaUrl;
                }
            }
        }

        return null;
    }

    public static string? ResolveStorePrefixedPath(string? pathPrefix, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var trimmed = path.Trim();
        if (trimmed.Contains('\\'))
        {
            return null;
        }

        if (trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return null;
        }

        if (!trimmed.StartsWith('/') && Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                   uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                ? uri.AbsoluteUri
                : null;
        }

        var normalizedPath = trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
        var prefix = NormalizePathPrefix(pathPrefix);
        if (string.IsNullOrEmpty(prefix))
        {
            return normalizedPath;
        }

        if (normalizedPath.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
            normalizedPath.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
        {
            return normalizedPath;
        }

        return prefix + normalizedPath;
    }

    public static string? ToAbsoluteUrl(HttpRequest? request, string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var trimmed = url.Trim();
        if (trimmed.Contains('\\'))
        {
            return null;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return uri.AbsoluteUri;
        }

        if (!trimmed.StartsWith('/') || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return null;
        }

        if (request == null || !request.Host.HasValue)
        {
            return trimmed;
        }

        var scheme = string.IsNullOrWhiteSpace(request.Scheme) ? "https" : request.Scheme;
        var pathBase = request.PathBase.HasValue ? request.PathBase.ToUriComponent().TrimEnd('/') : string.Empty;
        var effectivePath = !string.IsNullOrEmpty(pathBase) &&
                            !trimmed.Equals(pathBase, StringComparison.OrdinalIgnoreCase) &&
                            !trimmed.StartsWith(pathBase + "/", StringComparison.OrdinalIgnoreCase)
            ? $"{pathBase}{trimmed}"
            : trimmed;
        return $"{scheme}://{request.Host.ToUriComponent()}{effectivePath}";
    }
}
