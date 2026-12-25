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
    /// <param name="httpContext">The request to check.</param>
    /// <param name="storeSettingsService">Gives the Website URL of the store.</param>
    /// <param name="corsPolicyProvider">Gives the CORS policy of the endpoint, or the default one.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="isCustomHeaderEnough">
    /// Leaves out the check of the origin when <see cref="IsCustomHeaderOfScript"/>.
    /// </param>
    public static async Task<IActionResult?> ValidateAsync(
        HttpContext? httpContext,
        IMerchelloStoreSettingsService? storeSettingsService,
        ICorsPolicyProvider? corsPolicyProvider,
        CancellationToken ct,
        bool isCustomHeaderEnough = false)
    {
        if (httpContext == null)
        {
            return Forbidden("Cross-site request rejected.");
        }

        if (!HasCustomHeader(httpContext.Request))
        {
            return Forbidden("Cross-site request rejected.");
        }

        return isCustomHeaderEnough && IsCustomHeaderOfScript(httpContext.Request)
            ? null
            : await ValidateOriginAsync(httpContext, storeSettingsService, corsPolicyProvider, ct);
    }

    public static bool HasCustomHeader(HttpRequest request) =>
        !string.IsNullOrWhiteSpace(request.Headers["X-Requested-With"].ToString()) ||
        !string.IsNullOrWhiteSpace(request.Headers["X-Merchello-Csrf"].ToString());

    /// <summary>
    /// Whether a script or a server sent the custom header. A browser sends it to another address only after the CORS
    /// policy there allowed it, also a named policy (<c>app.UseCors("name")</c>) that cannot be looked up here. Not so in
    /// an Android app that shows web pages: that adds <c>X-Requested-With</c> to page visits and pictures too.
    /// </summary>
    public static bool IsCustomHeaderOfScript(HttpRequest request) =>
        HasCustomHeader(request) &&
        request.Headers["Sec-Fetch-Mode"].ToString().Trim().ToLowerInvariant() is not ("navigate" or "no-cors");

    /// <summary>
    /// The origin part of <see cref="ValidateAsync"/>, without the custom header. On its own it is not enough for a
    /// mutating method.
    /// </summary>
    public static async Task<IActionResult?> ValidateOriginAsync(
        HttpContext httpContext,
        IMerchelloStoreSettingsService? storeSettingsService,
        ICorsPolicyProvider? corsPolicyProvider,
        CancellationToken ct)
    {
        var request = httpContext.Request;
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
