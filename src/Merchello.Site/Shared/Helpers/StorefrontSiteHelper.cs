using Merchello.Core;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Umbraco.Cms.Core.Models.PublishedContent;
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
}
