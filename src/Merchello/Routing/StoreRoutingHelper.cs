using Merchello.Core;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Web;
using Umbraco.Extensions;

namespace Merchello.Routing;

/// <summary>
/// Centralizes multi-store resolution and path-prefix handling shared across
/// <see cref="ProductContentFinder"/>, <see cref="CheckoutContentFinder"/>,
/// <see cref="Middleware.MerchelloStoreContextMiddleware"/>, and checkout/storefront controllers.
/// </summary>
internal static class StoreRoutingHelper
{
    public const string StashedRootKeyItemKey = Constants.MultiStore.StoreUmbracoRootKeyHttpContextItemKey;
    public const string StashedPickerTokenItemKey = "Merchello.Routing.PickerStoreToken";
    public const string StashedPathPrefixItemKey = Constants.MultiStore.StorePathPrefixHttpContextItemKey;

    public static string NormalizePathPrefix(string? pathPrefix)
    {
        if (string.IsNullOrWhiteSpace(pathPrefix))
        {
            return string.Empty;
        }

        var trimmed = pathPrefix.Trim().Trim('/');
        return string.IsNullOrEmpty(trimmed) ? string.Empty : "/" + trimmed;
    }

    public static bool MatchesPathPrefix(string rawPath, string? pathPrefix)
    {
        var normalizedPrefix = NormalizePathPrefix(pathPrefix);
        if (string.IsNullOrEmpty(normalizedPrefix))
        {
            return true;
        }

        var normalizedPath = "/" + (rawPath ?? string.Empty).Trim().TrimStart('/');
        if (normalizedPath.Equals(normalizedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return normalizedPath.StartsWith(normalizedPrefix + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Strips a leading path prefix (e.g. "/uk") from a trimmed relative path (e.g. "uk/checkout" -> "checkout").
    /// Returns the original path unchanged if the prefix does not match on a segment boundary.
    /// </summary>
    public static string StripPathPrefix(string trimmedRelativePath, string? pathPrefix)
    {
        var normalizedPrefix = NormalizePathPrefix(pathPrefix);
        if (string.IsNullOrEmpty(normalizedPrefix))
        {
            return trimmedRelativePath;
        }

        var prefixSegments = normalizedPrefix.Trim('/');
        if (trimmedRelativePath.Equals(prefixSegments, StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        if (trimmedRelativePath.StartsWith(prefixSegments + "/", StringComparison.OrdinalIgnoreCase))
        {
            return trimmedRelativePath[(prefixSegments.Length + 1)..];
        }

        return trimmedRelativePath;
    }

    /// <summary>
    /// Resolves the best path prefix for a store on the current request host (used for URL generation on checkout/storefront).
    /// </summary>
    public static string ResolveStorePathPrefixForRequest(
        MerchelloStore? store,
        string? host,
        string? requestPath = null,
        string? umbracoDomainPathPrefix = null)
    {
        var normalizedUmbracoPrefix = NormalizePathPrefix(umbracoDomainPathPrefix);
        if (!string.IsNullOrEmpty(normalizedUmbracoPrefix))
        {
            return normalizedUmbracoPrefix;
        }

        if (store?.Domains == null || store.Domains.Count == 0)
        {
            return string.Empty;
        }

        var normalizedHost = string.IsNullOrWhiteSpace(host) ? string.Empty : host.Trim().ToLowerInvariant();
        var hostWithoutPort = normalizedHost.Contains(':') ? normalizedHost.Split(':')[0] : normalizedHost;

        // If the incoming request path already matches one of this store's prefixes on this host (or wildcard), prefer it.
        if (!string.IsNullOrWhiteSpace(requestPath))
        {
            var matchedByPath = store.Domains
                .Where(d => !string.IsNullOrWhiteSpace(d.PathPrefix) &&
                            HostMatchesDomain(normalizedHost, hostWithoutPort, d.Hostname) &&
                            MatchesPathPrefix(requestPath, d.PathPrefix))
                .OrderByDescending(d => NormalizePathPrefix(d.PathPrefix).Length)
                .ThenByDescending(d => !string.IsNullOrWhiteSpace(d.Hostname))
                .ThenByDescending(d => d.IsPrimary)
                .FirstOrDefault();

            if (matchedByPath != null)
            {
                return NormalizePathPrefix(matchedByPath.PathPrefix);
            }
        }

        // Otherwise pick the store's primary binding matching the current host (exact host first, then host-agnostic).
        var hostBinding = store.Domains
            .Where(d => !string.IsNullOrWhiteSpace(d.Hostname) &&
                        !string.Equals(d.Hostname.Trim(), "*", StringComparison.Ordinal) &&
                        (string.Equals(d.Hostname.Trim(), normalizedHost, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(d.Hostname.Trim(), hostWithoutPort, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(d => d.IsPrimary)
            .ThenByDescending(d => NormalizePathPrefix(d.PathPrefix).Length)
            .FirstOrDefault();

        if (hostBinding != null)
        {
            return NormalizePathPrefix(hostBinding.PathPrefix);
        }

        var wildcardBinding = store.Domains
            .Where(d => (string.IsNullOrWhiteSpace(d.Hostname) ||
                         string.Equals(d.Hostname.Trim(), "*", StringComparison.Ordinal)) &&
                        !string.IsNullOrWhiteSpace(d.PathPrefix))
            .OrderByDescending(d => d.IsPrimary)
            .ThenByDescending(d => NormalizePathPrefix(d.PathPrefix).Length)
            .FirstOrDefault();

        return wildcardBinding != null ? NormalizePathPrefix(wildcardBinding.PathPrefix) : string.Empty;
    }

    public static string GetStashedPathPrefix(HttpContext? httpContext)
    {
        if (httpContext?.Items.TryGetValue(StashedPathPrefixItemKey, out var value) == true &&
            value is string prefix)
        {
            return NormalizePathPrefix(prefix);
        }

        return string.Empty;
    }

    public static string BuildCheckoutUrl(HttpContext? httpContext, string relativeCheckoutSuffix = "")
    {
        var prefix = GetStashedPathPrefix(httpContext);
        var suffix = string.IsNullOrWhiteSpace(relativeCheckoutSuffix)
            ? string.Empty
            : "/" + relativeCheckoutSuffix.Trim().TrimStart('/');
        return $"{prefix}/checkout{suffix}";
    }

    public static string BuildStoreHomeUrl(HttpContext? httpContext)
    {
        var prefix = GetStashedPathPrefix(httpContext);
        return string.IsNullOrEmpty(prefix) ? "/" : $"{prefix}/";
    }

    /// <summary>
    /// Resolves a safe storefront home URL for the active store. Only returns <c>/{prefix}/</c> when an
    /// Umbraco content root or domain actually exists for that path prefix; host-agnostic path-prefix stores
    /// without a dedicated Umbraco root fall back to <c>/</c> so "Return to store" links never 404.
    /// </summary>
    public static string ResolveSafeStoreHomeUrl(
        HttpContext? httpContext,
        IUmbracoContextAccessor? umbracoContextAccessor = null)
    {
        var prefix = GetStashedPathPrefix(httpContext);
        if (string.IsNullOrEmpty(prefix))
        {
            return "/";
        }

        IUmbracoContext? umbracoContext = null;
        if (umbracoContextAccessor != null)
        {
            umbracoContextAccessor.TryGetUmbracoContext(out umbracoContext);
        }

        return HasUmbracoRootForPrefix(httpContext, umbracoContext, prefix) ? $"{prefix}/" : "/";
    }

    public static bool HasUmbracoRootForPrefix(
        HttpContext? httpContext,
        IUmbracoContext? umbracoContext,
        string normalizedPrefix)
    {
        if (umbracoContext == null)
        {
            return false;
        }

        if (httpContext?.Items.TryGetValue(StashedRootKeyItemKey, out var rootObj) == true &&
            rootObj is Guid rootKey &&
            rootKey != Guid.Empty &&
            umbracoContext.Content?.GetById(rootKey) != null)
        {
            return true;
        }

        var domains = umbracoContext.Domains?.GetAll(includeWildcards: false);
        if (domains != null)
        {
            foreach (var domain in domains)
            {
                var domainPath = domain.Name;
                if (Uri.TryCreate(domainPath, UriKind.Absolute, out var uri))
                {
                    domainPath = uri.AbsolutePath;
                }
                else if (domainPath.Contains('/'))
                {
                    var slashIndex = domainPath.IndexOf('/');
                    domainPath = domainPath[slashIndex..];
                }

                var domainPrefix = NormalizePathPrefix(domainPath);
                if (string.Equals(domainPrefix, normalizedPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <c>true</c> when <paramref name="redirectUrl"/> targets the checkout post-purchase step,
    /// matching both default (<c>/checkout/post-purchase/...</c>) and path-prefixed
    /// (<c>/{prefix}/checkout/post-purchase/...</c>) local routes.
    /// </summary>
    public static bool IsPostPurchaseRedirect(string? redirectUrl)
    {
        if (string.IsNullOrWhiteSpace(redirectUrl))
        {
            return false;
        }

        var trimmed = redirectUrl.Trim();
        if (!trimmed.StartsWith("/", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.StartsWith("/\\", StringComparison.Ordinal))
        {
            return false;
        }

        var pathOnly = trimmed.Split(['?', '#'], 2)[0];
        return pathOnly.StartsWith("/checkout/post-purchase/", StringComparison.OrdinalIgnoreCase) ||
               pathOnly.Contains("/checkout/post-purchase/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Applies the active store's stashed path prefix (e.g. "/uk") to relative Merchello checkout paths
    /// such as "/checkout/confirmation/{id}" or "/checkout/post-purchase/{id}" while leaving external URLs
    /// and already-prefixed paths untouched.
    /// </summary>
    public static string? ApplyStorePrefixToCheckoutPath(HttpContext? httpContext, string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return url;
        }

        var prefix = GetStashedPathPrefix(httpContext);
        if (string.IsNullOrEmpty(prefix))
        {
            return url;
        }

        var trimmed = url.Trim();
        if (trimmed.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, prefix, StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        const string checkoutRoot = "/checkout";
        if (trimmed.StartsWith(checkoutRoot, StringComparison.OrdinalIgnoreCase) &&
            (trimmed.Length == checkoutRoot.Length || trimmed[checkoutRoot.Length] is '/' or '?'))
        {
            return prefix + trimmed;
        }

        return trimmed;
    }

    /// <summary>
    /// Resolves store context during Umbraco content finding (which executes during <c>UseRouting</c>
    /// prior to <see cref="Middleware.MerchelloStoreContextMiddleware"/>) and stashes the resolved
    /// root key, store picker token, and matched path prefix on <see cref="HttpContext.Items"/>.
    /// </summary>
    public static async Task<(MerchelloStore? Store, bool IsMultiStoreActive, string PathPrefix)> ResolveForContentFinderAsync(
        IPublishedRequestBuilder request,
        HttpContext? httpContext,
        IUmbracoContextAccessor? umbracoContextAccessor,
        IMerchelloMultiStoreService? multiStoreService,
        IStoreContext? storeContext)
    {
        if (multiStoreService == null)
        {
            return (null, false, string.Empty);
        }

        var explicitHeader = httpContext?.Request.Headers[Constants.MultiStore.StoreHeaderName].FirstOrDefault();
        var explicitQuery = httpContext?.Request.Query[Constants.MultiStore.StoreQueryParam].FirstOrDefault();
        var explicitToken = !string.IsNullOrWhiteSpace(explicitHeader) ? explicitHeader.Trim() : explicitQuery?.Trim();

        Guid? umbracoRootKey = null;
        string? pickerToken = null;
        string? domainPathPrefix = null;

        if (request.Domain != null)
        {
            domainPathPrefix = NormalizePathPrefix(request.Domain.Uri?.AbsolutePath);

            if (umbracoContextAccessor != null &&
                umbracoContextAccessor.TryGetUmbracoContext(out var umbracoContext) &&
                umbracoContext.Content?.GetById(request.Domain.ContentId) is { } domainRoot)
            {
                umbracoRootKey = domainRoot.Key;
                var pickerValue = domainRoot.Value<string>(Constants.MultiStore.StorePickerPropertyAlias);
                if (!string.IsNullOrWhiteSpace(pickerValue))
                {
                    pickerToken = pickerValue.Trim();
                }
            }
        }

        var effectiveToken = !string.IsNullOrWhiteSpace(explicitToken) ? explicitToken : pickerToken;
        var host = httpContext?.Request.Host.Value ?? request.Uri?.Authority;
        var rawPath = "/" + (request.AbsolutePathDecoded ?? string.Empty).TrimStart('/');

        // When Umbraco only matched a catch-all root domain (no path prefix) and no explicit header/query
        // token was provided, let a more specific path-prefix store binding (e.g. "/eu" or "/uk") win
        // before falling back to the root node's store picker or root key.
        MerchelloStore? resolvedStore = null;
        var isMultiStoreActive = false;
        try
        {
            if (string.IsNullOrWhiteSpace(explicitToken) &&
                string.IsNullOrEmpty(domainPathPrefix) &&
                !string.Equals(rawPath, "/", StringComparison.Ordinal))
            {
                var (pathMatchedStore, pathMultiStore) = await multiStoreService.ResolveStoreAsync(
                    explicitStoreToken: null,
                    umbracoRootKey: null,
                    host,
                    rawPath);

                if (pathMatchedStore != null)
                {
                    var matchedPrefix = ResolveStorePathPrefixForRequest(pathMatchedStore, host, rawPath);
                    if (!string.IsNullOrEmpty(matchedPrefix) && MatchesPathPrefix(rawPath, matchedPrefix))
                    {
                        resolvedStore = pathMatchedStore;
                        isMultiStoreActive = pathMultiStore;
                        umbracoRootKey = pathMatchedStore.Domains
                            .FirstOrDefault(d => d.UmbracoRootKey.HasValue)?.UmbracoRootKey;
                        pickerToken = null;
                    }
                }
            }

            if (resolvedStore == null)
            {
                (resolvedStore, isMultiStoreActive) = await multiStoreService.ResolveStoreAsync(
                    effectiveToken,
                    umbracoRootKey,
                    host,
                    rawPath);
            }
        }
        catch (Exception ex) when (StartupStepGuard.IsMissingTableException(ex))
        {
            return (null, false, domainPathPrefix ?? string.Empty);
        }

        // Determine path prefix to strip: prefer matched Umbraco domain prefix or matched MerchelloStoreDomain prefix.
        var effectivePrefix = string.Empty;
        if (!string.IsNullOrEmpty(domainPathPrefix) && MatchesPathPrefix(rawPath, domainPathPrefix))
        {
            effectivePrefix = domainPathPrefix;
        }
        else if (resolvedStore != null)
        {
            var candidatePrefix = ResolveStorePathPrefixForRequest(resolvedStore, host, rawPath);
            if (!string.IsNullOrEmpty(candidatePrefix) && MatchesPathPrefix(rawPath, candidatePrefix))
            {
                effectivePrefix = candidatePrefix;
            }
        }

        if (httpContext != null)
        {
            if (umbracoRootKey.HasValue)
            {
                httpContext.Items[StashedRootKeyItemKey] = umbracoRootKey.Value;
            }

            if (!string.IsNullOrWhiteSpace(pickerToken))
            {
                httpContext.Items[StashedPickerTokenItemKey] = pickerToken;
            }

            if (!string.IsNullOrEmpty(effectivePrefix))
            {
                httpContext.Items[StashedPathPrefixItemKey] = effectivePrefix;
            }
        }

        if (resolvedStore != null && storeContext != null)
        {
            storeContext.SetStore(
                resolvedStore.Id,
                resolvedStore.StoreKey,
                resolvedStore.IsDefault,
                isMultiStoreActive,
                isAllStoresScope: false);
        }

        return (resolvedStore, isMultiStoreActive, effectivePrefix);
    }

    private static bool HostMatchesDomain(string normalizedHost, string hostWithoutPort, string? domainHost)
    {
        if (string.IsNullOrWhiteSpace(domainHost) || string.Equals(domainHost.Trim(), "*", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.IsNullOrEmpty(normalizedHost))
        {
            return false;
        }

        var trimmed = domainHost.Trim();
        return string.Equals(trimmed, normalizedHost, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, hostWithoutPort, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolves a store-specific checkout Razor view override (e.g. <c>Checkout/uk/SinglePage</c> or
    /// <c>Checkout/eu/_Layout</c>) when present in the host application, falling back cleanly to the
    /// default logical view name (e.g. <c>Checkout/SinglePage</c>).
    /// </summary>
    public static string ResolveStoreScopedCheckoutViewName(
        ICompositeViewEngine? viewEngine,
        ActionContext? actionContext,
        string logicalViewName,
        string? storeKey,
        bool isMainPage = true)
    {
        if (viewEngine == null ||
            actionContext == null ||
            string.IsNullOrWhiteSpace(logicalViewName) ||
            string.IsNullOrWhiteSpace(storeKey))
        {
            return logicalViewName;
        }

        var normalizedKey = storeKey.Trim().ToLowerInvariant();
        if (!IsSafeStoreViewKey(normalizedKey))
        {
            return logicalViewName;
        }

        const string checkoutPrefix = "Checkout/";
        if (!logicalViewName.StartsWith(checkoutPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return logicalViewName;
        }

        var leafName = logicalViewName[checkoutPrefix.Length..];
        if (string.IsNullOrWhiteSpace(leafName) || leafName.Contains('/'))
        {
            return logicalViewName;
        }

        var storeScopedName = $"{checkoutPrefix}{normalizedKey}/{leafName}";
        var found = viewEngine.FindView(actionContext, storeScopedName, isMainPage);
        return found.Success ? storeScopedName : logicalViewName;
    }

    private static bool IsSafeStoreViewKey(string key)
    {
        if (key.Length is 0 or > 64)
        {
            return false;
        }

        foreach (var ch in key)
        {
            var isAllowed = (ch >= 'a' && ch <= 'z') ||
                            (ch >= '0' && ch <= '9') ||
                            ch is '-' or '_';
            if (!isAllowed)
            {
                return false;
            }
        }

        return true;
    }
}
