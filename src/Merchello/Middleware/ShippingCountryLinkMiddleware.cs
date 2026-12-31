using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Services;
using Constants = Merchello.Core.Constants;

namespace Merchello.Middleware;

/// <summary>
/// Shows a first-time visitor the prices of the country in <c>?shippingCountry=DE</c>. Product feeds for another country
/// use it, so the product page shows the price of the feed. A visitor who already chose a country or has a basket keeps
/// their own country.
/// </summary>
public class ShippingCountryLinkMiddleware(
    RequestDelegate next,
    ILogger<ShippingCountryLinkMiddleware> logger,
    IRuntimeState? runtimeState = null)
{
    private static readonly PathString[] SystemPaths =
        ["/umbraco", "/api", "/App_Plugins", "/media", "/merchello", "/.well-known", "/sitemap-products.xml"];

    public async Task InvokeAsync(HttpContext context)
    {
        if (runtimeState is null || runtimeState.Level == RuntimeLevel.Run)
        {
            try
            {
                await UseCountryFromLinkAsync(context);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "The country in the link could not be used. The page shows the prices of the default country.");
            }
        }

        // Outside the try: an error of the page must reach the error handler.
        await next(context);
    }

    private static async Task UseCountryFromLinkAsync(HttpContext context)
    {
        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method) ||
            !request.Query.TryGetValue(Constants.QueryParameters.ShippingCountry, out var values) ||
            values.ToString().Trim() is not { Length: 2 } countryCode ||
            SystemPaths.Any(p => request.Path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var storeContext = context.RequestServices.GetService<IStoreContext>();
        if (request.Cookies.ContainsKey(StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.ShippingCountry, storeContext)) ||
            request.Cookies.ContainsKey(StorefrontCookieHelper.ResolveCookieName(Constants.Cookies.BasketId, storeContext)))
        {
            return;
        }

        var countries = await context.RequestServices.GetRequiredService<ILocationsService>()
            .GetAvailableCountriesAsync(new GetAvailableCountriesParameters(), context.RequestAborted);
        if (countries.FirstOrDefault(c => c.Code.Equals(countryCode, StringComparison.OrdinalIgnoreCase)) is not { } country)
        {
            return;
        }

        var storefrontContext = context.RequestServices.GetRequiredService<IStorefrontContextService>();
        var currency = await storefrontContext.ResolveCurrencyForCountryAsync(country.Code, context.RequestAborted);
        storefrontContext.SetShippingCountry(country.Code, null, currency.CurrencyCode);
    }
}
