using Merchello.Core;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Web;
using Umbraco.Extensions;

namespace Merchello.Middleware;

/// <summary>
/// Resolves the ambient <see cref="IStoreContext"/> for each HTTP request in strict priority order:
/// 1) Explicit <c>X-Merchello-Store</c> header or <c>?storeId=</c> query param (RBAC-checked on Backoffice APIs),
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
        IUmbracoContextAccessor? umbracoContextAccessor = null)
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

            var isBackofficeApi = path.StartsWith("/umbraco/api/v1", StringComparison.OrdinalIgnoreCase);
            var isAllRequested = isBackofficeApi &&
                string.Equals(explicitToken, Constants.MultiStore.AllStoresScopeToken, StringComparison.OrdinalIgnoreCase);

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

            if (isBackofficeApi && resolvedStore != null)
            {
                var currentUser = backOfficeSecurityAccessor?.BackOfficeSecurity?.CurrentUser;
                if (currentUser != null)
                {
                    if (isAllRequested)
                    {
                        var allStores = await multiStoreService.GetAllStoresAsync(includeInactive: false, context.RequestAborted);
                        var accessible = permissionEvaluator.FilterAccessibleStores(currentUser, allStores);
                        if (accessible.Count >= 2 || permissionEvaluator.IsAdministrator(currentUser))
                        {
                            storeContext.SetStore(
                                resolvedStore.Id,
                                resolvedStore.StoreKey,
                                resolvedStore.IsDefault,
                                isMultiStoreActive,
                                isAllStoresScope: true);
                            await next(context);
                            return;
                        }
                    }

                    if (!permissionEvaluator.HasStoreAccess(currentUser, resolvedStore))
                    {
                        if (!string.IsNullOrWhiteSpace(explicitToken))
                        {
                            context.Response.StatusCode = StatusCodes.Status403Forbidden;
                            context.Response.ContentType = "application/json";
                            await context.Response.WriteAsync(
                                """{"error":"You do not have permission to access the requested store."}""",
                                context.RequestAborted);
                            return;
                        }

                        // Implicit default store was restricted; transparently switch to the user's first accessible store.
                        var allStores = await multiStoreService.GetAllStoresAsync(includeInactive: false, context.RequestAborted);
                        var accessible = permissionEvaluator.FilterAccessibleStores(currentUser, allStores);
                        if (accessible.Count > 0)
                        {
                            resolvedStore = accessible[0];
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
            }
        }
        catch (Exception ex)
        {
            // Never block requests if DB is still running initial startup migrations
            logger.LogDebug(ex, "Store context resolution fell back to default store for path {Path}", path);
        }

        await next(context);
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
