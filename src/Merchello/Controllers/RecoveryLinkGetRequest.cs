using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// Tells who sends <c>GET /api/merchello/checkout/recover/{token}</c>. Headless shops restored the basket that way
/// before there was a <c>POST</c>, and that goes on working. Whoever only opens or previews the address restores nothing.
/// </summary>
internal static class RecoveryLinkGetRequest
{
    private static readonly string[] PurposeHeaders = ["Sec-Purpose", "Purpose", "X-Purpose", "X-Moz"];
    private static readonly string[] EarlyPurposes = ["prefetch", "prerender", "preview"];

    /// <summary>Whether a script or a server asks, not a page visit, picture, frame, prefetch or link preview.</summary>
    public static bool IsFromScriptOrServer(HttpRequest request)
    {
        if (PurposeHeaders
            .Select(name => request.Headers[name].ToString())
            .Any(value => EarlyPurposes.Any(purpose => value.Contains(purpose, StringComparison.OrdinalIgnoreCase))))
        {
            return false;
        }

        var destination = request.Headers["Sec-Fetch-Dest"].ToString().Trim();
        return destination.Length > 0
            ? destination.Equals("empty", StringComparison.OrdinalIgnoreCase)
            // Older browsers do not send that header, but only a page visit asks for HTML.
            : !request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Refuses a script of another site, by the same origin rules as every storefront change.</summary>
    public static async Task<IActionResult?> ValidateOriginAsync(
        HttpContext httpContext,
        IMerchelloStoreSettingsService? storeSettingsService,
        ICorsPolicyProvider? corsPolicyProvider,
        CancellationToken ct)
    {
        // No page can set this header itself. Behind a proxy of the shop the address of the page differs from this host.
        var isSameOrigin = httpContext.Request.Headers["Sec-Fetch-Site"].ToString().Trim()
            .Equals("same-origin", StringComparison.OrdinalIgnoreCase);
        return isSameOrigin
            ? null
            : await StorefrontCsrfValidator.ValidateOriginAsync(httpContext, storeSettingsService, corsPolicyProvider, ct);
    }
}
