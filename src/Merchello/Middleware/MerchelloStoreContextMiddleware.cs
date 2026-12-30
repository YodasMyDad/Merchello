using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.ApiKeys.Models;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;
using Umbraco.Extensions;

namespace Merchello.Middleware;

/// <summary>
/// Resolves the ambient <see cref="IStoreContext"/> for each HTTP request in strict priority order:
/// 1) Explicit <c>X-Merchello-Store</c> header or <c>?storeId=</c> query param (RBAC-checked on Backoffice APIs &amp; hubs),
/// 2) Umbraco published site root <c>merchelloStorePicker</c> property or <c>merchelloStoreDomains.UmbracoRootKey</c>,
/// 3) Request <c>Host</c> + longest matching path prefix in <c>merchelloStoreDomains</c>,
/// 4) Default store (<c>IsDefault = true</c> / <c>"default"</c>).
/// </summary>
public class MerchelloStoreContextMiddleware(
    RequestDelegate next,
    ILogger<MerchelloStoreContextMiddleware> logger,
    IRuntimeState? runtimeState = null)
{
    private const string VersionedApiPathPrefix = "/umbraco/api/v";

    /// <summary>What the last successful lookup said. With one store, every request is for that store.</summary>
    private volatile bool _hasOneStore;

    public async Task InvokeAsync(
        HttpContext context,
        IStoreContext storeContext,
        IMerchelloMultiStoreService multiStoreService,
        IMerchelloPermissionEvaluator permissionEvaluator,
        IBackOfficeSecurityAccessor? backOfficeSecurityAccessor = null,
        IUmbracoContextAccessor? umbracoContextAccessor = null,
        IAuthorizationHelper? authorizationHelper = null)
    {
        if (runtimeState is not null && runtimeState.Level != Umbraco.Cms.Core.RuntimeLevel.Run)
        {
            await next(context);
            return;
        }

        if (StaticFileRequest.IsStaticFile(context))
        {
            await next(context);
            return;
        }

        var path = context.Request.Path.Value ?? string.Empty;

        // Umbraco.AI's own endpoints are a "soft" backoffice path: store auto-switching still applies so Merchello AI
        // tools run in the right store, but users without any accessible Merchello store are never blocked here.
        var isSoftBackofficePath = path.StartsWith("/umbraco/ai/", StringComparison.OrdinalIgnoreCase);
        var isBackofficeApi =
            IsMerchelloBackofficeApiRequest(context, path) ||
            isSoftBackofficePath ||
            path.StartsWith("/umbraco/merchello/presenceHub", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/umbraco/merchello/dataSyncHub", StringComparison.OrdinalIgnoreCase);
        var hasExplicitRequestToken = false;

        try
        {
            var isPublicSitemapPath = IsPublicSitemapPath(path);
            var explicitHeader = isPublicSitemapPath
                ? null
                : context.Request.Headers[Constants.MultiStore.StoreHeaderName].FirstOrDefault();
            var explicitQuery = isPublicSitemapPath
                ? null
                : context.Request.Query[Constants.MultiStore.StoreQueryParam].FirstOrDefault();
            var explicitToken = !string.IsNullOrWhiteSpace(explicitHeader) ? explicitHeader.Trim() : explicitQuery?.Trim();
            hasExplicitRequestToken = !string.IsNullOrWhiteSpace(explicitToken);

            var isAllRequested = isBackofficeApi &&
                string.Equals(explicitToken, Constants.MultiStore.AllStoresScopeToken, StringComparison.OrdinalIgnoreCase);
            var isAccessibleBootstrap = TryGetVersionedApiRouteRemainder(path, out var accessibleRemainder) &&
                accessibleRemainder.Equals("/stores/accessible", StringComparison.OrdinalIgnoreCase);
            var skipSingleStoreApply = false;

            Guid? umbracoRootKey = null;
            string? umbracoDomainPathPrefix = null;
            if (string.IsNullOrWhiteSpace(explicitToken))
            {
                // First check stashed context from virtual Merchello content finders (ProductContentFinder / CheckoutContentFinder),
                // whose virtual IPublishedContent nodes do not have an Umbraco site root parent.
                if (context.Items.TryGetValue(StoreRoutingHelper.StashedRootKeyItemKey, out var stashedRootObj) &&
                    stashedRootObj is Guid stashedRootKey && stashedRootKey != Guid.Empty)
                {
                    umbracoRootKey = stashedRootKey;
                }

                if (context.Items.TryGetValue(StoreRoutingHelper.StashedPickerTokenItemKey, out var stashedPickerObj) &&
                    stashedPickerObj is string stashedPicker && !string.IsNullOrWhiteSpace(stashedPicker))
                {
                    explicitToken = stashedPicker.Trim();
                }

                if (umbracoContextAccessor != null &&
                    umbracoContextAccessor.TryGetUmbracoContext(out var umbracoContext) &&
                    umbracoContext.PublishedRequest is { } publishedRequest)
                {
                    if (publishedRequest.Domain?.Uri != null)
                    {
                        umbracoDomainPathPrefix = StoreRoutingHelper.NormalizePathPrefix(publishedRequest.Domain.Uri.AbsolutePath);
                    }

                    if (publishedRequest.PublishedContent is { } publishedContent)
                    {
                        var root = publishedContent.Root();
                        if (root != null)
                        {
                            umbracoRootKey ??= root.Key;
                            if (string.IsNullOrWhiteSpace(explicitToken))
                            {
                                var pickerValue = root.Value<string>(Constants.MultiStore.StorePickerPropertyAlias);
                                if (!string.IsNullOrWhiteSpace(pickerValue))
                                {
                                    explicitToken = pickerValue.Trim();
                                }
                            }
                        }
                    }

                    if (!umbracoRootKey.HasValue && publishedRequest.Domain != null &&
                        umbracoContext.Content?.GetById(publishedRequest.Domain.ContentId) is { } domainRoot)
                    {
                        umbracoRootKey = domainRoot.Key;
                        if (string.IsNullOrWhiteSpace(explicitToken))
                        {
                            var pickerValue = domainRoot.Value<string>(Constants.MultiStore.StorePickerPropertyAlias);
                            if (!string.IsNullOrWhiteSpace(pickerValue))
                            {
                                explicitToken = pickerValue.Trim();
                            }
                        }
                    }
                }
            }

            MerchelloStore? resolvedStore = null;
            var isMultiStoreActive = false;

            // When Umbraco only matched a catch-all root domain (no path prefix) and no explicit header/query
            // token was provided, let a more specific path-prefix store binding (e.g. "/eu" or "/uk") win
            // before falling back to the root node's picker/key.
            if (!hasExplicitRequestToken &&
                !isBackofficeApi &&
                string.IsNullOrEmpty(umbracoDomainPathPrefix) &&
                !string.IsNullOrWhiteSpace(path) &&
                !string.Equals(path, "/", StringComparison.Ordinal))
            {
                var (pathMatchedStore, pathMultiStore) = await FindStoreAsync(token: null, rootKey: null);
                if (pathMatchedStore != null)
                {
                    var matchedPrefix = StoreRoutingHelper.ResolveStorePathPrefixForRequest(
                        pathMatchedStore,
                        context.Request.Host.Value,
                        path);
                    if (!string.IsNullOrEmpty(matchedPrefix) &&
                        StoreRoutingHelper.MatchesPathPrefix(path, matchedPrefix))
                    {
                        resolvedStore = pathMatchedStore;
                        isMultiStoreActive = pathMultiStore;
                        umbracoRootKey = pathMatchedStore.Domains
                            .FirstOrDefault(d => d.UmbracoRootKey.HasValue)?.UmbracoRootKey;
                    }
                }
            }

            if (resolvedStore == null)
            {
                (resolvedStore, isMultiStoreActive) = await FindStoreAsync(isAllRequested ? null : explicitToken, umbracoRootKey);
            }

            _hasOneStore = !isMultiStoreActive;

            var (isApiKeyRequest, pinnedApiKeyStoreId) = isBackofficeApi
                ? ResolveApiKeyScope(context)
                : (false, (Guid?)null);

            // Enforce store pinning for M2M Admin API keys BEFORE unknown/inactive store 404 checks
            // so store-pinned callers always get a uniform 403 for any store other than their pinned store
            // (preventing store-existence / inactive-store enumeration).
            if (isApiKeyRequest && pinnedApiKeyStoreId.HasValue)
            {
                if (isAllRequested)
                {
                    await WriteForbiddenAsync(context, "This API key is pinned to a specific store and cannot use All Stores scope.");
                    return;
                }

                var pinnedStore = resolvedStore != null && resolvedStore.Id == pinnedApiKeyStoreId.Value
                    ? resolvedStore
                    : await multiStoreService.GetStoreByIdAsync(pinnedApiKeyStoreId.Value, context.RequestAborted);
                if (pinnedStore == null || !pinnedStore.IsActive)
                {
                    await WriteForbiddenAsync(context, "The store pinned to this API key is inactive or no longer exists.");
                    return;
                }

                if (hasExplicitRequestToken)
                {
                    var matchesPinnedById = Guid.TryParse(explicitToken, out var requestedPinnedId) &&
                                            pinnedStore.Id == requestedPinnedId;
                    var matchesPinnedByKey = string.Equals(pinnedStore.StoreKey, explicitToken, StringComparison.OrdinalIgnoreCase);
                    if (!matchesPinnedById && !matchesPinnedByKey)
                    {
                        await WriteForbiddenAsync(context, "This API key is not authorized to access the requested store.");
                        return;
                    }
                }

                resolvedStore = pinnedStore;
            }

            // Fail closed when a caller explicitly targets an unknown or archived/inactive store
            // (allow the switcher bootstrap endpoint to recover stale client sessionStorage cleanly).
            if (hasExplicitRequestToken && !isAllRequested && !isAccessibleBootstrap && resolvedStore != null)
            {
                var matchedById = Guid.TryParse(explicitToken, out var requestedId) && resolvedStore.Id == requestedId;
                var matchedByKey = string.Equals(resolvedStore.StoreKey, explicitToken, StringComparison.OrdinalIgnoreCase);
                if (!matchedById && !matchedByKey)
                {
                    await WriteStoreNotFoundAsync(context);
                    return;
                }
            }

            if (isBackofficeApi && resolvedStore != null)
            {
                if (isApiKeyRequest)
                {
                    if (!pinnedApiKeyStoreId.HasValue && isAllRequested)
                    {
                        storeContext.SetStore(
                            resolvedStore.Id,
                            resolvedStore.StoreKey,
                            resolvedStore.IsDefault,
                            isMultiStoreActive,
                            isAllStoresScope: true);
                        storeContext.SetAllowedStores(null);
                        skipSingleStoreApply = true;
                    }
                }
                else
                {
                var currentUser = ResolveBackOfficeUser(context, backOfficeSecurityAccessor, authorizationHelper);
                if (currentUser != null)
                {
                    if (isAllRequested)
                    {
                        var allStores = await multiStoreService.GetAllStoresAsync(includeInactive: false, context.RequestAborted);
                        var accessible = permissionEvaluator.FilterAccessibleStores(currentUser, allStores);
                        if (permissionEvaluator.IsAdministrator(currentUser) ||
                            (accessible.Count >= 2 && accessible.Count >= allStores.Count))
                        {
                            storeContext.SetStore(
                                resolvedStore.Id,
                                resolvedStore.StoreKey,
                                resolvedStore.IsDefault,
                                isMultiStoreActive,
                                isAllStoresScope: true);
                            storeContext.SetAllowedStores(null);
                            skipSingleStoreApply = true;
                        }
                        else if (accessible.Count >= 2)
                        {
                            var includesDefaultStore = accessible.Any(s => s.IsDefault);
                            if (IsMutatingProviderManagementRequest(context.Request.Method, path))
                            {
                                await WriteForbiddenAsync(
                                    context,
                                    "Select a specific store to manage store provider overrides. Modifying global provider defaults requires access to all active stores or Administrator privileges.");
                                return;
                            }

                            var anchor = accessible.FirstOrDefault(s => s.IsDefault) ?? accessible[0];
                            storeContext.SetStore(
                                anchor.Id,
                                anchor.StoreKey,
                                anchor.IsDefault,
                                isMultiStoreActive,
                                isAllStoresScope: true);
                            storeContext.SetAllowedStores(
                                accessible.Select(s => s.Id).ToList(),
                                includesDefaultStore: includesDefaultStore);
                            skipSingleStoreApply = true;
                        }
                        else if (accessible.Count == 1)
                        {
                            resolvedStore = accessible[0];
                        }
                        else
                        {
                            await WriteForbiddenAsync(context);
                            return;
                        }
                    }

                    if (!skipSingleStoreApply && !permissionEvaluator.HasStoreAccess(currentUser, resolvedStore))
                    {
                        if (!string.IsNullOrWhiteSpace(explicitToken) && !isAllRequested)
                        {
                            await WriteForbiddenAsync(context);
                            return;
                        }

                        // Implicit default store was restricted; transparently switch to the user's first accessible store,
                        // or fail closed with 403 if the user has zero accessible stores.
                        var allStores = await multiStoreService.GetAllStoresAsync(includeInactive: false, context.RequestAborted);
                        var accessible = permissionEvaluator.FilterAccessibleStores(currentUser, allStores);
                        if (accessible.Count > 0)
                        {
                            resolvedStore = accessible[0];
                        }
                        else if (isSoftBackofficePath)
                        {
                            // e.g. a content editor using Umbraco.AI chat: never apply a store they cannot access,
                            // and let Merchello's AI tools fail closed per call.
                            resolvedStore = null;
                        }
                        else
                        {
                            await WriteForbiddenAsync(context);
                            return;
                        }
                    }
                }
                }
            }

            if (!skipSingleStoreApply && resolvedStore != null)
            {
                storeContext.SetStore(
                    resolvedStore.Id,
                    resolvedStore.StoreKey,
                    resolvedStore.IsDefault,
                    isMultiStoreActive,
                    isAllStoresScope: false);
                storeContext.SetAllowedStores(null);

                // Resolve and stash effective store path prefix (e.g. "/uk") and Umbraco root key
                // for checkout redirects and multi-store storefront URLs.
                if (!isBackofficeApi)
                {
                    var stashedPrefix = StoreRoutingHelper.GetStashedPathPrefix(context);
                    var resolvedPrefix = !string.IsNullOrEmpty(stashedPrefix)
                        ? stashedPrefix
                        : StoreRoutingHelper.ResolveStorePathPrefixForRequest(
                            resolvedStore,
                            context.Request.Host.Value,
                            path,
                            umbracoDomainPathPrefix);
                    context.Items[StoreRoutingHelper.StashedPathPrefixItemKey] = resolvedPrefix;

                    if (umbracoRootKey.HasValue)
                    {
                        context.Items[StoreRoutingHelper.StashedRootKeyItemKey] = umbracoRootKey.Value;
                    }
                    else if (!context.Items.ContainsKey(StoreRoutingHelper.StashedRootKeyItemKey) &&
                             resolvedStore.Domains.FirstOrDefault(d => d.UmbracoRootKey.HasValue)?.UmbracoRootKey is { } domainRootKey)
                    {
                        context.Items[StoreRoutingHelper.StashedRootKeyItemKey] = domainRootKey;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (isBackofficeApi && (!isSoftBackofficePath || hasExplicitRequestToken))
            {
                logger.LogError(ex, "Store context resolution failed for backoffice request {Path}; failing closed.", path);
                if (!context.Response.HasStarted)
                {
                    await WriteStoreResolutionUnavailableAsync(context);
                }

                return;
            }

            if (!CanUseDefaultStore(ex, path, hasExplicitRequestToken, isSoftBackofficePath))
            {
                // The default store has other prices, another currency and another cart
                logger.LogError(ex, "Could not find out which store the request for {Path} is for. The answer is 503.", path);
                await ServiceUnavailableResponse.WriteAsync(
                    context,
                    "The shop is not available at the moment. Please retry shortly.",
                    "The shop is not available at the moment. Please try again shortly.");
                return;
            }

            logger.LogWarning(ex, "Could not find out which store the request for {Path} is for. Using the default store.", path);
        }

        await next(context);

        Task<(MerchelloStore? Store, bool IsMultiStoreActive)> FindStoreAsync(string? token, Guid? rootKey) =>
            TransientDatabaseRetry.ExecuteAsync(
                () => multiStoreService.ResolveStoreAsync(token, rootKey, context.Request.Host.Value, path, context.RequestAborted),
                logger,
                "Finding the store of a request",
                context.RequestAborted,
                retriesSqliteLocks: false);
    }

    /// <summary>
    /// Whether a request whose store is not known may go on. That is safe when the shop has no tables or only one store,
    /// and for Umbraco's own pages, which need no store.
    /// </summary>
    private bool CanUseDefaultStore(Exception exception, string path, bool hasExplicitRequestToken, bool isSoftBackofficePath)
    {
        if (StartupStepGuard.IsMissingTableException(exception) || StartupStepGuard.IsMissingColumnException(exception))
        {
            return true;
        }

        if (hasExplicitRequestToken)
        {
            return false;
        }

        return _hasOneStore || isSoftBackofficePath || IsUmbracoPath(path);
    }

    private static bool IsUmbracoPath(string path) =>
        path.StartsWith("/umbraco", StringComparison.OrdinalIgnoreCase) &&
        !path.StartsWith("/umbraco/surface/", StringComparison.OrdinalIgnoreCase) &&
        !path.StartsWith("/umbraco/merchello/", StringComparison.OrdinalIgnoreCase);

    private static (bool IsApiKey, Guid? PinnedStoreId) ResolveApiKeyScope(HttpContext context)
    {
        if (context.Items.TryGetValue(CommerceApiKeyAuthenticationDefaults.AuthenticatedKeyItemKey, out var stashedObj) &&
            stashedObj is CommerceApiKey stashedKey)
        {
            return (true, stashedKey.StoreId.HasValue && stashedKey.StoreId.Value != Guid.Empty ? stashedKey.StoreId : null);
        }

        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(context.User))
        {
            return (true, CommerceApiKeyPrincipalHelper.GetPinnedStoreId(context.User));
        }

        return (false, null);
    }

    private static IUser? ResolveBackOfficeUser(
        HttpContext context,
        IBackOfficeSecurityAccessor? backOfficeSecurityAccessor,
        IAuthorizationHelper? authorizationHelper)
    {
        if (backOfficeSecurityAccessor?.BackOfficeSecurity?.CurrentUser is { } securityUser)
        {
            return securityUser;
        }

        if (authorizationHelper != null &&
            context.User?.Identity?.IsAuthenticated == true &&
            authorizationHelper.TryGetUmbracoUser(context.User, out var authUser))
        {
            return authUser;
        }

        return null;
    }

    private static async Task WriteForbiddenAsync(
        HttpContext context,
        string message = "You do not have permission to access the requested store.")
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(
            System.Text.Json.JsonSerializer.Serialize(new { error = message }),
            context.RequestAborted);
    }

    private static async Task WriteStoreResolutionUnavailableAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(
            """{"error":"Unable to verify store context for this request."}""",
            context.RequestAborted);
    }

    private static bool IsMutatingProviderManagementRequest(string method, string path)
    {
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) ||
            !TryGetVersionedApiRouteRemainder(path, out var route))
        {
            return false;
        }

        return route.StartsWith("/payment-providers", StringComparison.OrdinalIgnoreCase)
            || route.StartsWith("/shipping-providers", StringComparison.OrdinalIgnoreCase)
            || route.StartsWith("/fulfilment-providers", StringComparison.OrdinalIgnoreCase)
            || route.StartsWith("/tax-providers", StringComparison.OrdinalIgnoreCase)
            || route.StartsWith("/exchange-rate-providers", StringComparison.OrdinalIgnoreCase)
            || route.StartsWith("/address-lookup-providers", StringComparison.OrdinalIgnoreCase)
            || route.StartsWith("/search-providers", StringComparison.OrdinalIgnoreCase)
            || route.StartsWith("/review-providers", StringComparison.OrdinalIgnoreCase)
            || route.StartsWith("/upgrade", StringComparison.OrdinalIgnoreCase)
            || (route.StartsWith("/tax-groups", StringComparison.OrdinalIgnoreCase) &&
                !route.StartsWith("/tax-groups/preview-custom-item", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A request is a Merchello backoffice API call when routing matched a <see cref="MerchelloApiControllerBase"/>
    /// action, or (fail-closed fallback, e.g. before an endpoint is selected) when its path sits under
    /// <c>/umbraco/api/v{version}/</c> in any spelling Asp.Versioning accepts (<c>v1</c>, <c>v01</c>, <c>v1.0</c>, ...).
    /// </summary>
    private static bool IsMerchelloBackofficeApiRequest(HttpContext context, string path)
    {
        var controllerType = context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>()?.ControllerTypeInfo;
        return (controllerType != null && typeof(MerchelloApiControllerBase).IsAssignableFrom(controllerType)) ||
            TryGetVersionedApiRouteRemainder(path, out _);
    }

    /// <summary>
    /// For <c>/umbraco/api/v{version}/rest</c>, returns <c>/rest</c> so route checks behave identically for every
    /// API-version spelling. Returns <see langword="false"/> when the path is not a versioned backoffice API path.
    /// </summary>
    private static bool TryGetVersionedApiRouteRemainder(string path, out string remainder)
    {
        remainder = string.Empty;
        if (path.Length <= VersionedApiPathPrefix.Length ||
            !path.StartsWith(VersionedApiPathPrefix, StringComparison.OrdinalIgnoreCase) ||
            !char.IsAsciiDigit(path[VersionedApiPathPrefix.Length]))
        {
            return false;
        }

        var versionEnd = path.IndexOf('/', VersionedApiPathPrefix.Length);
        remainder = versionEnd < 0 ? string.Empty : path[versionEnd..];
        return true;
    }

    private static async Task WriteStoreNotFoundAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(
            """{"error":"The requested store was not found or is inactive."}""",
            context.RequestAborted);
    }

    private static bool IsPublicSitemapPath(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        var trimmed = path.TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        var lastSlash = trimmed.LastIndexOf('/');
        var segment = lastSlash >= 0 ? trimmed.AsSpan(lastSlash + 1) : trimmed.AsSpan();
        if (segment.Equals("sitemap-products.xml", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        const string prefix = "sitemap-products-";
        const string suffix = ".xml";
        if (segment.Length > prefix.Length + suffix.Length &&
            segment.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            segment.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            var digits = segment.Slice(prefix.Length, segment.Length - prefix.Length - suffix.Length);
            foreach (var ch in digits)
            {
                if (!char.IsAsciiDigit(ch))
                {
                    return false;
                }
            }

            return digits.Length > 0;
        }

        return false;
    }
}
