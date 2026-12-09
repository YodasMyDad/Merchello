using Merchello.Core;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;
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
    ILogger<MerchelloStoreContextMiddleware> logger)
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
        var path = context.Request.Path.Value ?? string.Empty;
        if (ShouldSkipPath(path))
        {
            await next(context);
            return;
        }

        try
        {
            var explicitHeader = context.Request.Headers[Constants.MultiStore.StoreHeaderName].FirstOrDefault();
            var explicitQuery = context.Request.Query[Constants.MultiStore.StoreQueryParam].FirstOrDefault();
            var explicitToken = !string.IsNullOrWhiteSpace(explicitHeader) ? explicitHeader.Trim() : explicitQuery?.Trim();
            var hasExplicitRequestToken = !string.IsNullOrWhiteSpace(explicitToken);

            var isBackofficeApi =
                path.StartsWith("/umbraco/api/v1", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("/umbraco/merchello/presenceHub", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("/umbraco/merchello/dataSyncHub", StringComparison.OrdinalIgnoreCase);
            var isAllRequested = isBackofficeApi &&
                string.Equals(explicitToken, Constants.MultiStore.AllStoresScopeToken, StringComparison.OrdinalIgnoreCase);
            var isAccessibleBootstrap = path.Equals("/umbraco/api/v1/stores/accessible", StringComparison.OrdinalIgnoreCase);

            Guid? umbracoRootKey = null;
            if (string.IsNullOrWhiteSpace(explicitToken) &&
                umbracoContextAccessor != null &&
                umbracoContextAccessor.TryGetUmbracoContext(out var umbracoContext) &&
                umbracoContext.PublishedRequest?.PublishedContent is { } publishedContent)
            {
                var root = publishedContent.Root();
                if (root != null)
                {
                    umbracoRootKey = root.Key;
                    var pickerValue = root.Value<string>(Constants.MultiStore.StorePickerPropertyAlias);
                    if (!string.IsNullOrWhiteSpace(pickerValue))
                    {
                        explicitToken = pickerValue.Trim();
                    }
                }
            }

            var (resolvedStore, isMultiStoreActive) = await multiStoreService.ResolveStoreAsync(
                isAllRequested ? null : explicitToken,
                umbracoRootKey,
                context.Request.Host.Value,
                path,
                context.RequestAborted);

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
                            await next(context);
                            return;
                        }

                        if (accessible.Count >= 2)
                        {
                            var anchor = accessible.FirstOrDefault(s => s.IsDefault) ?? accessible[0];
                            storeContext.SetStore(
                                anchor.Id,
                                anchor.StoreKey,
                                anchor.IsDefault,
                                isMultiStoreActive,
                                isAllStoresScope: true);
                            storeContext.SetAllowedStores(
                                accessible.Select(s => s.Id).ToList(),
                                includesDefaultStore: accessible.Any(s => s.IsDefault));
                            await next(context);
                            return;
                        }

                        if (accessible.Count == 1)
                        {
                            resolvedStore = accessible[0];
                        }
                        else
                        {
                            await WriteForbiddenAsync(context);
                            return;
                        }
                    }

                    if (!permissionEvaluator.HasStoreAccess(currentUser, resolvedStore))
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

            if (resolvedStore != null)
            {
                storeContext.SetStore(
                    resolvedStore.Id,
                    resolvedStore.StoreKey,
                    resolvedStore.IsDefault,
                    isMultiStoreActive,
                    isAllStoresScope: false);
                storeContext.SetAllowedStores(null);
            }
        }
        catch (Exception ex)
        {
            // Never block requests if DB is still running initial startup migrations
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

    private static async Task WriteForbiddenAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(
            """{"error":"You do not have permission to access the requested store."}""",
            context.RequestAborted);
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
