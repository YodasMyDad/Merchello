using Merchello.Core.Shared.Helpers;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Http;

namespace Merchello.Core.Storefront.Helpers;

/// <summary>
/// The delivery country the shopper chose in the storefront: in this request, else in the cookie of an earlier one.
/// The values come from the browser, so check them against the countries the store delivers to.
/// </summary>
internal static class ShopperCountry
{
    public static string CountryOverrideKey(IStoreContext? storeContext) =>
        ScopeKey("merchello:ShippingCountryOverride", storeContext);

    public static string RegionOverrideKey(IStoreContext? storeContext) =>
        ScopeKey("merchello:ShippingRegionOverride", storeContext);

    public static (string? CountryCode, string? RegionCode) Read(HttpContext? httpContext, IStoreContext? storeContext)
    {
        if (httpContext == null)
        {
            return (null, null);
        }

        if (httpContext.Items.TryGetValue(CountryOverrideKey(storeContext), out var chosen) &&
            chosen is string countryCode &&
            !string.IsNullOrWhiteSpace(countryCode))
        {
            return (countryCode, httpContext.Items.TryGetValue(RegionOverrideKey(storeContext), out var region) ? region as string : null);
        }

        var cookies = httpContext.Request.Cookies;
        var countryCookie = StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.ShippingCountry, storeContext);
        var regionCookie = StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.ShippingRegion, storeContext);
        return cookies.TryGetValue(countryCookie, out countryCode!)
            ? (countryCode, cookies.TryGetValue(regionCookie, out var regionCode) ? regionCode : null)
            : (null, null);
    }

    private static string ScopeKey(string prefix, IStoreContext? storeContext)
    {
        var storeId = storeContext?.CurrentStoreId ?? Guid.Empty;
        return storeId == Guid.Empty ? prefix : $"{prefix}:{storeId:N}";
    }
}
