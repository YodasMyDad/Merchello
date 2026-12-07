using Merchello.Core.Shared.Models;
using Microsoft.AspNetCore.Http;

namespace Merchello.Core.Shared.Helpers;

/// <summary>
/// Builds consistent <see cref="CookieOptions"/> for appending and deleting Merchello storefront/checkout cookies,
/// ensuring cross-site SPA configurations (SameSite=None + Secure, custom Domain/Path) apply identically on writes and deletes.
/// </summary>
public static class StorefrontCookieHelper
{
    /// <summary>
    /// Builds cookie options for writing a cookie.
    /// </summary>
    public static CookieOptions BuildAppendOptions(
        StorefrontCookieSettings? settings,
        HttpContext? httpContext,
        DateTimeOffset expires,
        bool httpOnly,
        SameSiteMode defaultSameSite = SameSiteMode.Lax,
        bool requireSecureWhenDefault = false,
        bool isEssential = false)
    {
        var sameSite = settings?.SameSite ?? defaultSameSite;
        var secure = ResolveSecure(sameSite, httpContext, requireSecureWhenDefault);
        var path = NormalizePath(settings?.Path);
        var domain = NormalizeDomain(settings?.Domain);

        var options = new CookieOptions
        {
            Expires = expires,
            HttpOnly = httpOnly,
            Secure = secure,
            SameSite = sameSite,
            Path = path,
            IsEssential = isEssential
        };

        if (domain != null)
        {
            options.Domain = domain;
        }

        return options;
    }

    /// <summary>
    /// Builds matching cookie options for deleting a cookie.
    /// Browsers require matching Path, Domain, Secure, and SameSite attributes to clear cross-site cookies.
    /// </summary>
    public static CookieOptions BuildDeleteOptions(
        StorefrontCookieSettings? settings,
        HttpContext? httpContext,
        bool httpOnly,
        SameSiteMode defaultSameSite = SameSiteMode.Lax,
        bool requireSecureWhenDefault = false)
    {
        var sameSite = settings?.SameSite ?? defaultSameSite;
        var secure = ResolveSecure(sameSite, httpContext, requireSecureWhenDefault);
        var path = NormalizePath(settings?.Path);
        var domain = NormalizeDomain(settings?.Domain);

        var options = new CookieOptions
        {
            HttpOnly = httpOnly,
            Secure = secure,
            SameSite = sameSite,
            Path = path
        };

        if (domain != null)
        {
            options.Domain = domain;
        }

        return options;
    }

    private static bool ResolveSecure(SameSiteMode sameSite, HttpContext? httpContext, bool requireSecureWhenDefault)
    {
        // Browsers reject SameSite=None cookies unless Secure=true.
        if (sameSite == SameSiteMode.None)
        {
            return true;
        }

        if (requireSecureWhenDefault)
        {
            return true;
        }

        return httpContext?.Request.IsHttps ?? true;
    }

    private static string NormalizePath(string? path)
        => string.IsNullOrWhiteSpace(path) ? "/" : path.Trim();

    private static string? NormalizeDomain(string? domain)
        => string.IsNullOrWhiteSpace(domain) ? null : domain.Trim();
}
