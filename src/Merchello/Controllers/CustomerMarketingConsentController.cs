using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Settings.Models;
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
/// Handles browser confirmation (GET/POST) for optional GDPR marketing double-opt-in links
/// at /marketing/confirm.
/// </summary>
[Route("marketing/confirm")]
[Route("{storePrefix}/marketing/confirm")]
[Route("{storePrefix1}/{storePrefix2}/marketing/confirm")]
public class CustomerMarketingConsentController(
    ICustomerService customerService,
    IOptions<CheckoutSettings> checkoutSettings,
    IOptions<MerchelloSettings> merchelloSettings,
    ILogger<CustomerMarketingConsentController> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IRateLimiter? rateLimiter = null,
    IStoreContext? storeContext = null,
    IUmbracoContextAccessor? umbracoContextAccessor = null) : Controller
{
    private const int MaxConfirmAttemptsPerMinute = 20;

    private string EffectiveStoreKeyForViews =>
        !string.IsNullOrWhiteSpace(storeContext?.CurrentStoreKey)
            ? storeContext.CurrentStoreKey
            : Core.Constants.MultiStore.DefaultStoreKey;

    /// <summary>
    /// Renders a confirmation page so email link scanners/prefetchers do not accidentally confirm consent on GET.
    /// </summary>
    [HttpGet("")]
    public async Task<IActionResult> Index([FromQuery] string? token, CancellationToken ct)
    {
        if (!MatchesActiveStorePrefix())
        {
            return NotFound();
        }

        ApplySensitiveTokenPageHeaders();

        var (effectiveCheckout, effectiveStore) = await ResolveSettingsAsync(ct);

        var storeHomeUrl = StoreRoutingHelper.ResolveSafeStoreHomeUrl(HttpContext, umbracoContextAccessor);
        var checkoutBaseUrl = StoreRoutingHelper.BuildCheckoutUrl(HttpContext);
        var confirmActionUrl = BuildConfirmActionUrl();
        var viewName = ResolveCheckoutViewName("Checkout/MarketingConsentConfirm");
        var layoutName = ResolveCheckoutLayoutName();

        if (string.IsNullOrWhiteSpace(token))
        {
            return View(viewName, new MarketingConsentConfirmViewModel(
                effectiveCheckout,
                effectiveStore,
                token: null,
                isProcessed: true,
                isSuccess: false,
                message: "This confirmation link is missing a valid token.",
                confirmActionUrl: confirmActionUrl,
                messageKey: "checkout.marketingConfirmMissingToken")
            {
                StoreHomeUrl = storeHomeUrl,
                CheckoutBaseUrl = checkoutBaseUrl,
                LayoutViewName = layoutName
            });
        }

        return View(viewName, new MarketingConsentConfirmViewModel(
            effectiveCheckout,
            effectiveStore,
            token: token,
            isProcessed: false,
            isSuccess: false,
            message: "Click the button below to confirm that you would like to receive marketing emails from us.",
            confirmActionUrl: confirmActionUrl,
            messageKey: "checkout.marketingConfirmPrompt")
        {
            StoreHomeUrl = storeHomeUrl,
            CheckoutBaseUrl = checkoutBaseUrl,
            LayoutViewName = layoutName
        });
    }

    /// <summary>
    /// Confirms marketing double opt-in using the Data-Protection signed token.
    /// </summary>
    [HttpPost("")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Confirm([FromQuery] string? token, [FromForm(Name = "token")] string? formToken, CancellationToken ct)
    {
        if (!MatchesActiveStorePrefix())
        {
            return NotFound();
        }

        ApplySensitiveTokenPageHeaders();

        if (rateLimiter != null)
        {
            var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var rateResult = rateLimiter.TryAcquire($"marketing-confirm:{clientIp}", MaxConfirmAttemptsPerMinute, TimeSpan.FromMinutes(1));
            if (!rateResult.IsAllowed)
            {
                return StatusCode(StatusCodes.Status429TooManyRequests, "Too many requests. Please try again shortly.");
            }
        }

        var effectiveToken = !string.IsNullOrWhiteSpace(formToken) ? formToken : token;
        var result = await customerService.ConfirmMarketingOptInAsync(effectiveToken ?? string.Empty, ct);

        var (effectiveCheckout, effectiveStore) = await ResolveSettingsAsync(ct);
        var viewName = ResolveCheckoutViewName("Checkout/MarketingConsentConfirm");
        var layoutName = ResolveCheckoutLayoutName();
        return View(viewName, new MarketingConsentConfirmViewModel(
            effectiveCheckout,
            effectiveStore,
            token: null,
            isProcessed: true,
            isSuccess: result.Success,
            message: result.Message,
            confirmActionUrl: BuildConfirmActionUrl(),
            maskedEmail: result.MaskedEmail,
            messageKey: ResolveMessageKey(result.Status))
        {
            StoreHomeUrl = StoreRoutingHelper.ResolveSafeStoreHomeUrl(HttpContext, umbracoContextAccessor),
            CheckoutBaseUrl = StoreRoutingHelper.BuildCheckoutUrl(HttpContext),
            LayoutViewName = layoutName
        });
    }

    private bool MatchesActiveStorePrefix()
    {
        var routeValues = RouteData?.Values;
        var storePrefix = routeValues != null && routeValues.TryGetValue("storePrefix", out var p) ? p?.ToString() : null;
        var storePrefix1 = routeValues != null && routeValues.TryGetValue("storePrefix1", out var p1) ? p1?.ToString() : null;
        var storePrefix2 = routeValues != null && routeValues.TryGetValue("storePrefix2", out var p2) ? p2?.ToString() : null;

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

    private void ApplySensitiveTokenPageHeaders()
    {
        if (Response == null)
        {
            return;
        }

        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private static string ResolveMessageKey(MarketingConsentConfirmationStatus status) => status switch
    {
        MarketingConsentConfirmationStatus.MissingToken => "checkout.marketingConfirmMissingToken",
        MarketingConsentConfirmationStatus.Expired => "checkout.marketingConfirmExpired",
        MarketingConsentConfirmationStatus.Superseded => "checkout.marketingConfirmSuperseded",
        MarketingConsentConfirmationStatus.Confirmed => "checkout.marketingConfirmedMessage",
        MarketingConsentConfirmationStatus.AlreadyConfirmed => "checkout.marketingAlreadyConfirmedMessage",
        _ => "checkout.marketingConfirmInvalid"
    };

    private string ResolveCheckoutViewName(string logicalViewName)
    {
        var viewEngine = HttpContext?.RequestServices?.GetService(typeof(ICompositeViewEngine)) as ICompositeViewEngine;
        return StoreRoutingHelper.ResolveStoreScopedCheckoutViewName(
            viewEngine,
            ControllerContext,
            logicalViewName,
            EffectiveStoreKeyForViews,
            isMainPage: true);
    }

    private string ResolveCheckoutLayoutName()
    {
        var viewEngine = HttpContext?.RequestServices?.GetService(typeof(ICompositeViewEngine)) as ICompositeViewEngine;
        return StoreRoutingHelper.ResolveStoreScopedCheckoutViewName(
            viewEngine,
            ControllerContext,
            "Checkout/_Layout",
            EffectiveStoreKeyForViews,
            isMainPage: false);
    }

    private string BuildConfirmActionUrl()
    {
        var prefix = StoreRoutingHelper.GetStashedPathPrefix(HttpContext);
        return $"{prefix}/marketing/confirm";
    }

    private async Task<(CheckoutSettings Checkout, StoreSettings Store)> ResolveSettingsAsync(CancellationToken ct)
    {
        if (storeSettingsService != null)
        {
            try
            {
                var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
                return (runtime.Checkout, runtime.Merchello.Store ?? new StoreSettings());
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to resolve runtime store settings for marketing consent confirmation view.");
            }
        }

        return (checkoutSettings.Value, merchelloSettings.Value.Store ?? new StoreSettings());
    }
}
