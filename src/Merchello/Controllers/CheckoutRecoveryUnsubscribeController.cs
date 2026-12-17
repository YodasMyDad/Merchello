using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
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
/// Handles browser confirmation (GET/POST) and RFC 8058 List-Unsubscribe-Post one-click opt-outs
/// for abandoned-cart recovery emails at /checkout/recovery/unsubscribe.
/// </summary>
[Route("checkout/recovery/unsubscribe")]
[Route("{storePrefix}/checkout/recovery/unsubscribe")]
[Route("{storePrefix1}/{storePrefix2}/checkout/recovery/unsubscribe")]
public class CheckoutRecoveryUnsubscribeController(
    IAbandonedCheckoutService abandonedCheckoutService,
    IOptions<CheckoutSettings> checkoutSettings,
    IOptions<MerchelloSettings> merchelloSettings,
    ILogger<CheckoutRecoveryUnsubscribeController> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IRateLimiter? rateLimiter = null,
    IStoreContext? storeContext = null,
    IUmbracoContextAccessor? umbracoContextAccessor = null) : Controller
{
    private const int MaxUnsubscribeAttemptsPerMinute = 20;

    private string EffectiveStoreKeyForViews =>
        !string.IsNullOrWhiteSpace(storeContext?.CurrentStoreKey)
            ? storeContext.CurrentStoreKey
            : Core.Constants.MultiStore.DefaultStoreKey;

    /// <summary>
    /// Renders a confirmation page so email link scanners/prefetchers do not accidentally unsubscribe shoppers on GET.
    /// </summary>
    [HttpGet("")]
    public async Task<IActionResult> Index([FromQuery] string? token, CancellationToken ct)
    {
        ApplySensitiveTokenPageHeaders();

        var (effectiveCheckout, effectiveStore) = await ResolveSettingsAsync(ct);

        var storeHomeUrl = StoreRoutingHelper.ResolveSafeStoreHomeUrl(HttpContext, umbracoContextAccessor);
        var checkoutBaseUrl = StoreRoutingHelper.BuildCheckoutUrl(HttpContext);
        var viewName = ResolveCheckoutViewName("Checkout/RecoveryUnsubscribe");
        var layoutName = ResolveCheckoutLayoutName();

        if (string.IsNullOrWhiteSpace(token))
        {
            return View(viewName, new CheckoutRecoveryUnsubscribeViewModel(
                effectiveCheckout,
                effectiveStore,
                token: null,
                isProcessed: true,
                isSuccess: false,
                message: "This unsubscribe link is missing a valid token.",
                messageKey: "checkout.recoveryUnsubscribeMissingToken")
            {
                StoreHomeUrl = storeHomeUrl,
                CheckoutBaseUrl = checkoutBaseUrl,
                LayoutViewName = layoutName
            });
        }

        return View(viewName, new CheckoutRecoveryUnsubscribeViewModel(
            effectiveCheckout,
            effectiveStore,
            token: token,
            isProcessed: false,
            isSuccess: false,
            message: "Click the button below to stop receiving abandoned-cart reminder emails.",
            messageKey: "checkout.recoveryUnsubscribePrompt")
        {
            StoreHomeUrl = storeHomeUrl,
            CheckoutBaseUrl = checkoutBaseUrl,
            LayoutViewName = layoutName
        });
    }

    /// <summary>
    /// Processes unsubscribe requests from both the browser confirmation form and RFC 8058 mail clients
    /// (POST with List-Unsubscribe=One-Click). Authenticated by the Data-Protection signed token.
    /// </summary>
    [HttpPost("")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> Confirm([FromQuery] string? token, [FromForm(Name = "token")] string? formToken, CancellationToken ct)
    {
        ApplySensitiveTokenPageHeaders();

        if (rateLimiter != null)
        {
            var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var rateResult = rateLimiter.TryAcquire($"cart-unsubscribe:{clientIp}", MaxUnsubscribeAttemptsPerMinute, TimeSpan.FromMinutes(1));
            if (!rateResult.IsAllowed)
            {
                return StatusCode(StatusCodes.Status429TooManyRequests, "Too many requests. Please try again shortly.");
            }
        }

        var effectiveToken = !string.IsNullOrWhiteSpace(formToken) ? formToken : token;
        var result = await abandonedCheckoutService.UnsubscribeAsync(effectiveToken ?? string.Empty, ct);

        // RFC 8058 one-click mail clients (Gmail, Yahoo, Apple Mail) send List-Unsubscribe=One-Click and expect a 200 OK response
        var isOneClickClient = Request.HasFormContentType &&
                               string.Equals(Request.Form["List-Unsubscribe"].ToString(), "One-Click", StringComparison.OrdinalIgnoreCase);
        if (isOneClickClient)
        {
            if (!result.Success)
            {
                logger.LogWarning("RFC 8058 one-click unsubscribe rejected due to invalid token.");
                return BadRequest(new { success = false, message = result.Message });
            }

            return Ok(new { success = true, message = result.Message });
        }

        var (effectiveCheckout, effectiveStore) = await ResolveSettingsAsync(ct);
        var viewName = ResolveCheckoutViewName("Checkout/RecoveryUnsubscribe");
        var layoutName = ResolveCheckoutLayoutName();
        return View(viewName, new CheckoutRecoveryUnsubscribeViewModel(
            effectiveCheckout,
            effectiveStore,
            token: null,
            isProcessed: true,
            isSuccess: result.Success,
            message: result.Message,
            maskedEmail: result.MaskedEmail,
            messageKey: ResolveMessageKey(result.Status))
        {
            StoreHomeUrl = StoreRoutingHelper.ResolveSafeStoreHomeUrl(HttpContext, umbracoContextAccessor),
            CheckoutBaseUrl = StoreRoutingHelper.BuildCheckoutUrl(HttpContext),
            LayoutViewName = layoutName
        });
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

    private static string ResolveMessageKey(AbandonedCheckoutUnsubscribeStatus status) => status switch
    {
        AbandonedCheckoutUnsubscribeStatus.MissingToken => "checkout.recoveryUnsubscribeMissingToken",
        AbandonedCheckoutUnsubscribeStatus.Unsubscribed => "checkout.recoveryUnsubscribedMessage",
        _ => "checkout.recoveryUnsubscribeInvalid"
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
                logger.LogWarning(ex, "Failed to resolve runtime store settings for recovery unsubscribe view.");
            }
        }

        return (checkoutSettings.Value, merchelloSettings.Value.Store ?? new StoreSettings());
    }
}
