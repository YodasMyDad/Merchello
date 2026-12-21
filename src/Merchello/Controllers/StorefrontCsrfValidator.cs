using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// Shared CSRF validation for member-cookie authenticated storefront APIs
/// (<see cref="CustomerAccountApiController"/> and <see cref="StorefrontSavedPaymentMethodsController"/>).
/// Enforces a custom non-simple header (<c>X-Requested-With</c> or <c>X-Merchello-Csrf</c>)
/// plus trusted <c>Origin</c> / <c>Referer</c> / <c>Sec-Fetch-Site</c> checks.
/// </summary>
internal static class StorefrontCsrfValidator
{
    public static async Task<IActionResult?> ValidateAsync(
        HttpContext? httpContext,
        IMerchelloStoreSettingsService? storeSettingsService,
        ICorsPolicyProvider? corsPolicyProvider,
        CancellationToken ct)
    {
        if (httpContext == null)
        {
            return Forbidden("Cross-site request rejected.");
        }

        var request = httpContext.Request;
        var hasCustomCsrfHeader =
            !string.IsNullOrWhiteSpace(request.Headers["X-Requested-With"].ToString()) ||
            !string.IsNullOrWhiteSpace(request.Headers["X-Merchello-Csrf"].ToString());
        if (!hasCustomCsrfHeader)
        {
            return Forbidden("Cross-site request rejected.");
        }

        var originHeader = request.Headers.Origin.ToString().Trim();
        if (!string.IsNullOrEmpty(originHeader))
        {
            if (string.Equals(originHeader, "null", StringComparison.OrdinalIgnoreCase) ||
                !await TryIsTrustedRequestOriginAsync(httpContext, originHeader, storeSettingsService, corsPolicyProvider, ct))
            {
                return Forbidden("Cross-origin request rejected.");
            }
        }
        else
        {
            var refererHeader = request.Headers.Referer.ToString().Trim();
            if (!string.IsNullOrEmpty(refererHeader) &&
                !await TryIsTrustedRequestOriginAsync(httpContext, refererHeader, storeSettingsService, corsPolicyProvider, ct))
            {
                return Forbidden("Cross-origin request rejected.");
            }
        }

        // A present Origin has already been verified as trusted above. Browsers always send Origin on
        // cross-site mutating requests, so a cross-site fetch without one cannot be attributed to a trusted origin.
        var secFetchSite = request.Headers["Sec-Fetch-Site"].ToString().Trim();
        if (string.Equals(secFetchSite, "cross-site", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrEmpty(originHeader))
        {
            return Forbidden("Cross-site request rejected.");
        }

        return null;
    }

    private static ObjectResult Forbidden(string error) =>
        new(new { error }) { StatusCode = StatusCodes.Status403Forbidden };

    /// <summary>
    /// An Origin/Referer is trusted when it is the request's own host (ports equal, or both the default port of
    /// their scheme so TLS-terminating proxies work), the active store's Website URL origin, an origin the
    /// resolvable CORS policy allows with credentials, or (last resort) an already-written CORS response header.
    /// </summary>
    private static async Task<bool> TryIsTrustedRequestOriginAsync(
        HttpContext httpContext,
        string originOrUrl,
        IMerchelloStoreSettingsService? storeSettingsService,
        ICorsPolicyProvider? corsPolicyProvider,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(originOrUrl, UriKind.Absolute, out var uri) ||
            (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
             !uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        if (IsSameHostAsRequest(httpContext.Request, uri) ||
            await IsStoreWebsiteOriginAsync(uri, storeSettingsService, ct))
        {
            return true;
        }

        var normalizedOrigin = $"{uri.Scheme}://{uri.Authority}";
        return await IsAllowedByCorsPolicyWithCredentialsAsync(httpContext, corsPolicyProvider, normalizedOrigin) ||
               IsCorsApprovedOrigin(httpContext.Response, normalizedOrigin);
    }

    private static bool IsSameHostAsRequest(HttpRequest request, Uri uri)
    {
        if (!request.Host.HasValue ||
            !string.Equals(uri.Host, request.Host.Host, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var requestDefaultPort = IsHttpsRequest(request) ? 443 : 80;
        var requestPort = request.Host.Port ?? requestDefaultPort;
        return uri.Port == requestPort || (uri.IsDefaultPort && requestPort == requestDefaultPort);
    }

    private static async Task<bool> IsStoreWebsiteOriginAsync(
        Uri uri,
        IMerchelloStoreSettingsService? storeSettingsService,
        CancellationToken ct)
    {
        if (storeSettingsService == null)
        {
            return false;
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var websiteUrl = runtime?.Merchello?.Store?.WebsiteUrl;
        return !string.IsNullOrWhiteSpace(websiteUrl) &&
               Uri.TryCreate(websiteUrl.Trim(), UriKind.Absolute, out var websiteUri) &&
               (websiteUri.Scheme == Uri.UriSchemeHttps || websiteUri.Scheme == Uri.UriSchemeHttp) &&
               string.Equals(uri.Scheme, websiteUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(uri.Host, websiteUri.Host, StringComparison.OrdinalIgnoreCase) &&
               uri.Port == websiteUri.Port;
    }

    /// <summary>
    /// Resolves the CORS policy the way CorsMiddleware does (endpoint metadata first, then the default policy)
    /// because the middleware only writes Access-Control-Allow-Origin when the response starts.
    /// </summary>
    private static async Task<bool> IsAllowedByCorsPolicyWithCredentialsAsync(
        HttpContext httpContext,
        ICorsPolicyProvider? corsPolicyProvider,
        string origin)
    {
        if (corsPolicyProvider == null)
        {
            return false;
        }

        var corsMetadata = httpContext.GetEndpoint()?.Metadata.GetMetadata<ICorsMetadata>();
        if (corsMetadata is IDisableCorsAttribute)
        {
            return false;
        }

        var policy = (corsMetadata as ICorsPolicyMetadata)?.Policy ??
                     await corsPolicyProvider.GetPolicyAsync(httpContext, (corsMetadata as IEnableCorsAttribute)?.PolicyName);

        return policy is { AllowAnyOrigin: false, SupportsCredentials: true } &&
               policy.IsOriginAllowed(origin);
    }

    private static bool IsCorsApprovedOrigin(HttpResponse response, string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
        {
            return false;
        }

        var allowedOrigin = response.Headers.AccessControlAllowOrigin.ToString().Trim();
        return !string.IsNullOrEmpty(allowedOrigin) &&
               !string.Equals(allowedOrigin, "*", StringComparison.Ordinal) &&
               string.Equals(allowedOrigin, origin.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHttpsRequest(HttpRequest request)
        => request.IsHttps || string.Equals(request.Scheme, "https", StringComparison.OrdinalIgnoreCase);
}
