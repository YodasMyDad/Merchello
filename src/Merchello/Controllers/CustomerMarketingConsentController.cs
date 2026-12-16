using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Models;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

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
    IRateLimiter? rateLimiter = null) : Controller
{
    private const int MaxConfirmAttemptsPerMinute = 20;

    /// <summary>
    /// Renders a confirmation page so email link scanners/prefetchers do not accidentally confirm consent on GET.
    /// </summary>
    [HttpGet("")]
    public async Task<IActionResult> Index([FromQuery] string? token, CancellationToken ct)
    {
        var (effectiveCheckout, effectiveStore) = await ResolveSettingsAsync(ct);

        var storeHomeUrl = StoreRoutingHelper.BuildStoreHomeUrl(HttpContext);
        var checkoutBaseUrl = StoreRoutingHelper.BuildCheckoutUrl(HttpContext);
        var confirmActionUrl = BuildConfirmActionUrl();

        if (string.IsNullOrWhiteSpace(token))
        {
            return View("Checkout/MarketingConsentConfirm", new MarketingConsentConfirmViewModel(
                effectiveCheckout,
                effectiveStore,
                token: null,
                isProcessed: true,
                isSuccess: false,
                message: "This confirmation link is missing a valid token.",
                confirmActionUrl: confirmActionUrl)
            {
                StoreHomeUrl = storeHomeUrl,
                CheckoutBaseUrl = checkoutBaseUrl
            });
        }

        return View("Checkout/MarketingConsentConfirm", new MarketingConsentConfirmViewModel(
            effectiveCheckout,
            effectiveStore,
            token: token,
            isProcessed: false,
            isSuccess: false,
            message: "Click the button below to confirm that you would like to receive marketing emails from us.",
            confirmActionUrl: confirmActionUrl)
        {
            StoreHomeUrl = storeHomeUrl,
            CheckoutBaseUrl = checkoutBaseUrl
        });
    }

    /// <summary>
    /// Confirms marketing double opt-in using the Data-Protection signed token.
    /// </summary>
    [HttpPost("")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> Confirm([FromQuery] string? token, [FromForm(Name = "token")] string? formToken, CancellationToken ct)
    {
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
        return View("Checkout/MarketingConsentConfirm", new MarketingConsentConfirmViewModel(
            effectiveCheckout,
            effectiveStore,
            token: null,
            isProcessed: true,
            isSuccess: result.Success,
            message: result.Message,
            confirmActionUrl: BuildConfirmActionUrl(),
            maskedEmail: result.MaskedEmail)
        {
            StoreHomeUrl = StoreRoutingHelper.BuildStoreHomeUrl(HttpContext),
            CheckoutBaseUrl = StoreRoutingHelper.BuildCheckoutUrl(HttpContext)
        });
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
