using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Microsoft.AspNetCore.Http;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// The baskets a guest goes back to when the one in the basket cookie is gone. Used when a recovery link could not merge
/// two baskets, because one of them is being paid.
/// </summary>
internal static class SetAsideBasketCookie
{
    private const int MaxBaskets = 5;

    public static List<Guid> Read(HttpContext? httpContext, IStoreContext? storeContext) =>
        (httpContext?.Request.Cookies[ResolveName(storeContext)] ?? string.Empty)
        .Split('.', StringSplitOptions.RemoveEmptyEntries)
        .Take(MaxBaskets)
        .Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty)
        .Where(id => id != Guid.Empty)
        .Distinct()
        .ToList();

    public static void Write(
        HttpContext? httpContext,
        StorefrontCookieSettings? settings,
        IStoreContext? storeContext,
        IEnumerable<Guid> basketIds)
    {
        if (httpContext == null || httpContext.Response.HasStarted)
        {
            return;
        }

        httpContext.Response.Cookies.Append(
            ResolveName(storeContext),
            string.Join('.', basketIds.Distinct().Take(MaxBaskets).Select(id => id.ToString("N"))),
            StorefrontCookieHelper.BuildAppendOptions(
                settings,
                httpContext,
                expires: DateTimeOffset.UtcNow.AddDays(30),
                httpOnly: true));
    }

    /// <summary>
    /// Forgets the baskets, for example when a member signs out. Does nothing when the browser has no such cookie.
    /// </summary>
    public static void Delete(HttpContext? httpContext, StorefrontCookieSettings? settings, IStoreContext? storeContext)
    {
        var name = ResolveName(storeContext);
        if (httpContext == null || httpContext.Response.HasStarted || !httpContext.Request.Cookies.ContainsKey(name))
        {
            return;
        }

        httpContext.Response.Cookies.Delete(name, StorefrontCookieHelper.BuildDeleteOptions(settings, httpContext, httpOnly: true));
    }

    private static string ResolveName(IStoreContext? storeContext) =>
        StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.SetAsideBaskets, storeContext);
}
