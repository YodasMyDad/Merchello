using System.Diagnostics.CodeAnalysis;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Microsoft.AspNetCore.Http;

namespace Merchello.Core.Shared.Helpers;

/// <summary>
/// Builds consistent <see cref="CookieOptions"/> and store-scoped cookie names for Merchello storefront/checkout cookies,
/// ensuring cross-site SPA configurations (SameSite=None + Secure, custom Domain/Path) apply identically on writes and deletes,
/// and isolating baskets/currency/country cookies per store on shared hostnames (e.g. /uk vs /eu).
/// </summary>
public static class StorefrontCookieHelper
{
    /// <summary>
    /// Resolves the effective cookie name for the current store.
    /// The original store (key <c>default</c>) keeps the exact legacy cookie name; every other store has its own
    /// <c>{baseCookieName}_{storeKey}</c> cookie, so stores on one host never overwrite each other's baskets, currencies
    /// or shipping countries. Only the key counts, not which store is the default one: making another store the default
    /// must not rename its cookies, or shoppers lose their carts.
    /// </summary>
    public static string ResolveCookieName(string baseCookieName, IStoreContext? storeContext)
    {
        return HasOwnCookies(storeContext)
            ? $"{baseCookieName}_{storeContext.CurrentStoreKey.Trim().ToLowerInvariant()}"
            : baseCookieName;
    }

    /// <summary>
    /// The purpose that encrypts a cookie of the current store, so that another store cannot read it. By the store key, like
    /// the name of the cookie: making another store the default must not make the cookies of both unreadable.
    /// </summary>
    internal static string ResolveProtectorPurpose(string basePurpose, IStoreContext? storeContext) =>
        HasOwnCookies(storeContext) ? $"{basePurpose}:{storeContext.CurrentStoreId:N}" : basePurpose;

    internal static bool HasOwnCookies([NotNullWhen(true)] IStoreContext? storeContext) =>
        storeContext != null &&
        storeContext.CurrentStoreId != Guid.Empty &&
        !string.IsNullOrWhiteSpace(storeContext.CurrentStoreKey) &&
        !string.Equals(storeContext.CurrentStoreKey, Constants.MultiStore.DefaultStoreKey, StringComparison.OrdinalIgnoreCase);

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
