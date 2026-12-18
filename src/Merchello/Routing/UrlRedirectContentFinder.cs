using Merchello.Core.Seo.Helpers;
using Merchello.Core.Seo.Models;
using Merchello.Core.Seo.Services.Interfaces;
using Merchello.Core.Seo.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Web;

namespace Merchello.Routing;

/// <summary>
/// Fallback content finder that executes merchant-configured Merchello 301/302 URL redirects
/// only after Umbraco pages, live Merchello products, checkout routes, and Umbraco URL aliases
/// have all failed to match the incoming request path.
/// </summary>
public class UrlRedirectContentFinder(
    IServiceScopeFactory scopeFactory,
    ILogger<UrlRedirectContentFinder> logger,
    IHttpContextAccessor? httpContextAccessor = null,
    IUmbracoContextAccessor? umbracoContextAccessor = null) : IContentFinder
{
    public async Task<bool> TryFindContent(IPublishedRequestBuilder request)
    {
        var rawPath = request.AbsolutePathDecoded.Trim('/');
        if (string.IsNullOrEmpty(rawPath))
        {
            return false;
        }

        using var scope = scopeFactory.CreateScope();
        var urlRedirectService = scope.ServiceProvider.GetService<IUrlRedirectService>();
        if (urlRedirectService is null)
        {
            return false;
        }

        var storeContext = scope.ServiceProvider.GetService<IStoreContext>();
        var multiStoreService = scope.ServiceProvider.GetService<IMerchelloMultiStoreService>();

        var (resolvedStore, _, storePathPrefix) = await StoreRoutingHelper.ResolveForContentFinderAsync(
            request,
            httpContextAccessor?.HttpContext,
            umbracoContextAccessor,
            multiStoreService,
            storeContext);

        var path = StoreRoutingHelper.StripPathPrefix(rawPath, storePathPrefix);
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        var requestedCulture = !string.IsNullOrWhiteSpace(request.Culture)
            ? request.Culture
            : request.Domain?.Culture;

        var effectiveStoreId = resolvedStore?.Id ?? storeContext?.CurrentStoreId ?? Guid.Empty;
        var isDefaultStore = resolvedStore?.IsDefault ?? storeContext?.IsDefaultStore ?? true;

        var normalizedLookup = path.StartsWith('/') ? path : "/" + path;
        ResolvedUrlRedirect? match;
        try
        {
            match = await urlRedirectService.ResolveRedirectAsync(new ResolveUrlRedirectParameters
            {
                Path = normalizedLookup,
                Culture = requestedCulture,
                StoreId = effectiveStoreId == Guid.Empty ? null : effectiveStoreId,
                IsDefaultStore = isDefaultStore
            });
        }
        catch (Exception ex) when (StartupStepGuard.IsMissingTableException(ex))
        {
            logger.LogDebug(ex, "Skipping URL redirect lookup for '{Path}' because Merchello tables are not yet available.", normalizedLookup);
            return false;
        }

        if (match is null || string.IsNullOrWhiteSpace(match.TargetPath))
        {
            return false;
        }

        var targetPath = match.TargetPath;
        if (!string.IsNullOrEmpty(storePathPrefix))
        {
            if (targetPath == "/")
            {
                targetPath = storePathPrefix + "/";
            }
            else if (!StoreRoutingHelper.MatchesPathPrefix(targetPath, storePathPrefix))
            {
                targetPath = storePathPrefix + targetPath;
            }
        }

        // Defensive loop guard against redirecting back to the incoming request path
        if (string.Equals(targetPath.Trim('/'), rawPath.Trim('/'), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var escapedLocation = targetPath == "/"
            ? "/"
            : UrlRedirectPathHelper.EscapePathPreservingSlashes(targetPath);

        if (targetPath.EndsWith('/') && targetPath.Length > 1 && !escapedLocation.EndsWith('/'))
        {
            escapedLocation += "/";
        }

        var queryString = httpContextAccessor?.HttpContext?.Request.QueryString.Value;
        if (!string.IsNullOrEmpty(queryString))
        {
            escapedLocation += queryString;
        }

        if (match.StatusCode == 301)
        {
            request.SetRedirectPermanent(escapedLocation);
        }
        else
        {
            request.SetRedirect(escapedLocation, match.StatusCode);
        }

        logger.LogDebug(
            "Redirected unmatched path '{RawPath}' -> '{Location}' ({StatusCode})",
            rawPath,
            escapedLocation,
            match.StatusCode);

        return true;
    }
}
