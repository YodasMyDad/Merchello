using Merchello.Core;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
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

        var path = context.Request.Path.Value ?? string.Empty;
        if (ShouldSkipPath(path))
        {
            await next(context);
            return;
        }

        var isBackofficeApi =
            path.StartsWith("/umbraco/api/v1", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/umbraco/merchello/presenceHub", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/umbraco/merchello/dataSyncHub", StringComparison.OrdinalIgnoreCase);

        try
        {
            var explicitHeader = context.Request.Headers[Constants.MultiStore.StoreHeaderName].FirstOrDefault();
            var explicitQuery = context.Request.Query[Constants.MultiStore.StoreQueryParam].FirstOrDefault();
            var explicitToken = !string.IsNullOrWhiteSpace(explicitHeader) ? explicitHeader.Trim() : explicitQuery?.Trim();
            var hasExplicitRequestToken = !string.IsNullOrWhiteSpace(explicitToken);

            var isAllRequested = isBackofficeApi &&
                string.Equals(explicitToken, Constants.MultiStore.AllStoresScopeToken, StringComparison.OrdinalIgnoreCase);
            var isAccessibleBootstrap = path.Equals("/umbraco/api/v1/stores/accessible", StringComparison.OrdinalIgnoreCase);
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
                var (pathMatchedStore, pathMultiStore) = await multiStoreService.ResolveStoreAsync(
                    explicitStoreToken: null,
                    umbracoRootKey: null,
                    context.Request.Host.Value,
                    path,
                    context.RequestAborted);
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
                (resolvedStore, isMultiStoreActive) = await multiStoreService.ResolveStoreAsync(
                    isAllRequested ? null : explicitToken,
                    umbracoRootKey,
                    context.Request.Host.Value,
                    path,
                    context.RequestAborted);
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
                            if (!includesDefaultStore &&
                                IsMutatingProviderManagementRequest(context.Request.Method, path))
                            {
                                await WriteForbiddenAsync(
                                    context,
                                    "Select a specific store to manage store provider overrides. Modifying global provider defaults requires Default Store access.");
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
                        else
                        {
                            await WriteForbiddenAsync(context);
                            return;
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
            if (isBackofficeApi)
            {
                logger.LogError(ex, "Store context resolution failed for backoffice request {Path}; failing closed.", path);
                if (!context.Response.HasStarted)
                {
                    await WriteStoreResolutionUnavailableAsync(context);
                }

                return;
            }

            // Never block public storefront requests if DB is still running initial startup migrations
            logger.LogDebug(ex, "Store context resolution fell back to default store for path {Path}", path);
        }

        await next(context);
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
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method))
        {
            return false;
        }

        return path.StartsWith("/umbraco/api/v1/payment-providers", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/umbraco/api/v1/shipping-providers", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/umbraco/api/v1/fulfilment-providers", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/umbraco/api/v1/tax-providers", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/umbraco/api/v1/exchange-rate-providers", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/umbraco/api/v1/address-lookup-providers", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/umbraco/api/v1/search-providers", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task WriteStoreNotFoundAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(
            """{"error":"The requested store was not found or is inactive."}""",
            context.RequestAborted);
    }

    private static bool ShouldSkipPath(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        return path.StartsWith("/App_Plugins/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/media/", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".css", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".map", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".woff2", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase);
    }
}
