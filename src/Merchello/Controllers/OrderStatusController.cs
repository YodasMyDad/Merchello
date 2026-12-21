using System.Globalization;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Models;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Web;

namespace Merchello.Controllers;

/// <summary>
/// MVC controller for the persistent HMAC-signed Guest Order Status page (<c>/checkout/order-status/{token}</c>)
/// and the rate-limited Guest Order Lookup page (<c>/checkout/order-lookup</c>).
/// Disabled automatically when <see cref="MerchelloSettings.EnableCheckout"/> is false.
/// </summary>
public class OrderStatusController(
    IOrderStatusLookupService orderStatusLookupService,
    IMerchelloStoreSettingsService storeSettingsService,
    IRateLimiter rateLimiter,
    ILogger<OrderStatusController> logger,
    IOptions<MerchelloSettings>? merchelloSettings = null,
    ICheckoutLocalizationService? checkoutLocalizationService = null,
    IStoreContext? storeContext = null,
    IUmbracoContextAccessor? umbracoContextAccessor = null) : Controller
{
    private const int MaxStatusViewRequestsPerMinute = 60;
    private const int MaxLookupRequestsPerWindowPerIp = 15;
    private const int MaxLookupRequestsPerWindowPerOrder = 5;
    private static readonly TimeSpan StatusViewRateWindow = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LookupRateWindow = TimeSpan.FromMinutes(15);

    [HttpGet("checkout/order-lookup")]
    [HttpGet("{storePrefix}/checkout/order-lookup")]
    [HttpGet("{storePrefix1}/{storePrefix2}/checkout/order-lookup")]
    public async Task<IActionResult> LookupForm(
        [FromRoute] string? storePrefix = null,
        [FromRoute] string? storePrefix1 = null,
        [FromRoute] string? storePrefix2 = null,
        CancellationToken ct = default)
    {
        if (merchelloSettings?.Value.EnableCheckout == false ||
            !MatchesActiveStorePrefix(storePrefix, storePrefix1, storePrefix2))
        {
            return NotFound();
        }

        ApplyNoStoreHeaders();
        var model = await BuildLookupViewModelAsync(ct: ct);
        return View(ResolveCheckoutViewName("Checkout/OrderLookup"), model);
    }

    [HttpPost("checkout/order-lookup")]
    [HttpPost("{storePrefix}/checkout/order-lookup")]
    [HttpPost("{storePrefix1}/{storePrefix2}/checkout/order-lookup")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> LookupSubmit(
        [FromForm] string? orderNumber,
        [FromForm] string? email,
        [FromRoute] string? storePrefix = null,
        [FromRoute] string? storePrefix1 = null,
        [FromRoute] string? storePrefix2 = null,
        CancellationToken ct = default)
    {
        if (merchelloSettings?.Value.EnableCheckout == false ||
            !MatchesActiveStorePrefix(storePrefix, storePrefix1, storePrefix2))
        {
            return NotFound();
        }

        ApplyNoStoreHeaders();

        var trimmedOrder = (orderNumber ?? string.Empty).Trim();
        var trimmedEmail = (email ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(trimmedOrder) || string.IsNullOrWhiteSpace(trimmedEmail))
        {
            var missingModel = await BuildLookupViewModelAsync(
                trimmedOrder,
                trimmedEmail,
                errorMessageKey: "checkout.orderLookupRequiredFields",
                errorMessageFallback: "Please enter both your order number and email address.",
                ct: ct);
            return View(ResolveCheckoutViewName("Checkout/OrderLookup"), missingModel);
        }

        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var normalizedOrderKey = trimmedOrder.TrimStart('#').Trim().ToUpperInvariant();
        var ipLimit = rateLimiter.TryAcquire(
            $"order-lookup-ip:{clientIp}",
            MaxLookupRequestsPerWindowPerIp,
            LookupRateWindow);
        var orderLimit = rateLimiter.TryAcquire(
            $"order-lookup:{clientIp}:{normalizedOrderKey}",
            MaxLookupRequestsPerWindowPerOrder,
            LookupRateWindow);

        if (!ipLimit.IsAllowed || !orderLimit.IsAllowed)
        {
            logger.LogWarning("Guest order lookup rate limit exceeded for IP {ClientIp}.", clientIp);
            Response.StatusCode = StatusCodes.Status429TooManyRequests;
            var limitedModel = await BuildLookupViewModelAsync(
                trimmedOrder,
                trimmedEmail,
                errorMessageKey: "checkout.orderLookupRateLimited",
                errorMessageFallback: "Too many lookup attempts. Please wait a few minutes and try again.",
                isRateLimited: true,
                ct: ct);
            return View(ResolveCheckoutViewName("Checkout/OrderLookup"), limitedModel);
        }

        var (order, token, _) = await orderStatusLookupService.LookupOrderAsync(
            trimmedOrder,
            trimmedEmail,
            cancellationToken: ct);

        if (order == null || string.IsNullOrWhiteSpace(token))
        {
            // Identical generic message for unknown order numbers and wrong emails (zero existence oracle)
            var notFoundModel = await BuildLookupViewModelAsync(
                trimmedOrder,
                trimmedEmail,
                errorMessageKey: "checkout.orderLookupNotFound",
                errorMessageFallback: "We couldn't find an order matching that order number and email address.",
                ct: ct);
            return View(ResolveCheckoutViewName("Checkout/OrderLookup"), notFoundModel);
        }

        // PRG redirect to the persistent store-prefixed signed status URL
        var statusPath = StoreRoutingHelper.BuildCheckoutUrl(HttpContext, $"/order-status/{token}");
        return Redirect(statusPath);
    }

    [HttpGet("checkout/order-status/{token}")]
    [HttpGet("{storePrefix}/checkout/order-status/{token}")]
    [HttpGet("{storePrefix1}/{storePrefix2}/checkout/order-status/{token}")]
    public async Task<IActionResult> Status(
        string token,
        [FromRoute] string? storePrefix = null,
        [FromRoute] string? storePrefix1 = null,
        [FromRoute] string? storePrefix2 = null,
        CancellationToken ct = default)
    {
        if (merchelloSettings?.Value.EnableCheckout == false ||
            !MatchesActiveStorePrefix(storePrefix, storePrefix1, storePrefix2))
        {
            return NotFound();
        }

        ApplyNoStoreHeaders();

        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var limit = rateLimiter.TryAcquire(
            $"order-status:{clientIp}",
            MaxStatusViewRequestsPerMinute,
            StatusViewRateWindow);
        if (!limit.IsAllowed)
        {
            logger.LogWarning("Guest order status rate limit exceeded for IP {ClientIp}.", clientIp);
            Response.StatusCode = StatusCodes.Status429TooManyRequests;
            var limitedModel = await BuildStatusViewModelAsync(null, isRateLimited: true, ct: ct);
            return View(ResolveCheckoutViewName("Checkout/OrderStatus"), limitedModel);
        }

        var order = await orderStatusLookupService.GetOrderStatusByTokenAsync(token, cancellationToken: ct);
        if (order == null)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
        }

        var model = await BuildStatusViewModelAsync(order, isRateLimited: false, ct: ct);
        return View(ResolveCheckoutViewName("Checkout/OrderStatus"), model);
    }

    private string ResolveCheckoutViewName(string logicalViewName)
    {
        var viewEngine = HttpContext?.RequestServices?.GetService(typeof(ICompositeViewEngine)) as ICompositeViewEngine;
        var storeKey = !string.IsNullOrWhiteSpace(storeContext?.CurrentStoreKey)
            ? storeContext!.CurrentStoreKey
            : Core.Constants.MultiStore.DefaultStoreKey;
        return StoreRoutingHelper.ResolveStoreScopedCheckoutViewName(
            viewEngine,
            ControllerContext,
            logicalViewName,
            storeKey,
            isMainPage: true);
    }

    private void ApplyNoStoreHeaders()
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
        Response.Headers["Pragma"] = "no-cache";
        Response.Headers["Expires"] = "0";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
    }

    private async Task<OrderLookupViewModel> BuildLookupViewModelAsync(
        string orderNumber = "",
        string email = "",
        string? errorMessageKey = null,
        string? errorMessageFallback = null,
        bool isRateLimited = false,
        CancellationToken ct = default)
    {
        var (culture, isRtl, localizedStrings, runtimeSettings) = await LoadPageContextAsync(ct);

        string? errorMessage = null;
        if (!string.IsNullOrEmpty(errorMessageKey))
        {
            errorMessage = localizedStrings.TryGetValue(errorMessageKey, out var localized) && !string.IsNullOrWhiteSpace(localized)
                ? localized
                : errorMessageFallback;
        }

        return new OrderLookupViewModel
        {
            OrderNumber = orderNumber,
            Email = email,
            ErrorMessage = errorMessage,
            IsRateLimited = isRateLimited,
            CheckoutSettings = runtimeSettings.Checkout,
            StoreSettings = runtimeSettings.Merchello.Store,
            Culture = culture,
            IsRightToLeft = isRtl,
            LocalizedStrings = localizedStrings,
            CheckoutBaseUrl = StoreRoutingHelper.BuildCheckoutUrl(HttpContext),
            StoreHomeUrl = StoreRoutingHelper.ResolveSafeStoreHomeUrl(HttpContext, umbracoContextAccessor)
        };
    }

    private async Task<OrderStatusPageViewModel> BuildStatusViewModelAsync(
        Core.Checkout.Dtos.OrderStatusViewDto? order,
        bool isRateLimited,
        CancellationToken ct)
    {
        var (culture, isRtl, localizedStrings, runtimeSettings) = await LoadPageContextAsync(ct);
        var checkoutBase = StoreRoutingHelper.BuildCheckoutUrl(HttpContext);

        return new OrderStatusPageViewModel
        {
            Order = order,
            IsRateLimited = isRateLimited,
            CheckoutSettings = runtimeSettings.Checkout,
            StoreSettings = runtimeSettings.Merchello.Store,
            Culture = culture,
            IsRightToLeft = isRtl,
            LocalizedStrings = localizedStrings,
            CheckoutBaseUrl = checkoutBase,
            OrderLookupUrl = $"{checkoutBase.TrimEnd('/')}/order-lookup",
            StoreHomeUrl = StoreRoutingHelper.ResolveSafeStoreHomeUrl(HttpContext, umbracoContextAccessor)
        };
    }

    private bool MatchesActiveStorePrefix(string? storePrefix, string? storePrefix1, string? storePrefix2)
    {
        var rawPrefix = !string.IsNullOrEmpty(storePrefix1) && !string.IsNullOrEmpty(storePrefix2)
            ? $"/{storePrefix1}/{storePrefix2}"
            : !string.IsNullOrEmpty(storePrefix)
                ? $"/{storePrefix}"
                : string.Empty;

        var routePrefix = StoreRoutingHelper.NormalizePathPrefix(rawPrefix);
        if (string.IsNullOrEmpty(routePrefix))
        {
            return true;
        }

        var stashedPrefix = StoreRoutingHelper.GetStashedPathPrefix(HttpContext);
        return string.Equals(routePrefix, stashedPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<(
        string Culture,
        bool IsRtl,
        Dictionary<string, string> LocalizedStrings,
        Core.Settings.Models.MerchelloStoreRuntimeSettings RuntimeSettings)> LoadPageContextAsync(CancellationToken ct)
    {
        var culture = !string.IsNullOrWhiteSpace(CultureInfo.CurrentUICulture.Name)
            ? CultureInfo.CurrentUICulture.Name
            : "en";
        var localizedStrings = checkoutLocalizationService != null
            ? await checkoutLocalizationService.GetLocalizedStringsAsync(culture, ct)
            : new Dictionary<string, string>();
        var isRtl = checkoutLocalizationService?.IsRightToLeft(culture)
            ?? (culture.StartsWith("ar", StringComparison.OrdinalIgnoreCase) ||
                culture.StartsWith("he", StringComparison.OrdinalIgnoreCase));
        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        return (culture, isRtl, localizedStrings, runtimeSettings);
    }
}
