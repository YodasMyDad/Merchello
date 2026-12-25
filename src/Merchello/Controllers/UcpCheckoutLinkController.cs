using System.Globalization;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Services;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Models;
using Merchello.Routing;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Umbraco.Cms.Core.Web;

namespace Merchello.Controllers;

/// <summary>
/// Opens the checkout of an agent on the shop's own checkout page, for what the agent cannot do for the buyer: sign in,
/// agree to the terms or pay with a method that needs the buyer. The link is the <c>continue_url</c> of a UCP session.
/// Opening it only changes the visitor's cookies and session: link previews open links too, and the agent may still pay.
/// </summary>
[AllowAnonymous]
[ApiExplorerSettings(IgnoreApi = true)]
public class UcpCheckoutLinkController(
    IDataProtectionProvider dataProtection,
    IProtocolSessionStore protocolSessionStore,
    ICheckoutService checkoutService,
    ICheckoutSessionService checkoutSessionService,
    IInvoiceService invoiceService,
    IMerchelloStoreSettingsService storeSettingsService,
    ICheckoutLocalizationService checkoutLocalizationService,
    IRateLimiter rateLimiter,
    IStoreContext storeContext,
    ICompositeViewEngine viewEngine,
    IUmbracoContextAccessor umbracoContextAccessor) : Controller
{
    private const int MaxLinksPerMinute = 20;

    [HttpGet("ucp/checkout/{token}")]
    [HttpGet("{storePrefix}/ucp/checkout/{token}")]
    [HttpGet("{storePrefix1}/{storePrefix2}/ucp/checkout/{token}")]
    public async Task<IActionResult> ContinueCheckout(string token, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";

        var settings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        if (!settings.Merchello.EnableCheckout)
        {
            return NotFound();
        }

        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (!rateLimiter.TryAcquire($"ucp-checkout-link:{clientIp}", MaxLinksPerMinute, TimeSpan.FromMinutes(1)).IsAllowed)
        {
            return await ShowStatusAsync(
                settings,
                StatusCodes.Status429TooManyRequests,
                "rate-limited",
                ("checkout.recoveryRateLimitedHeading", "Too many attempts"),
                ("checkout.agentLinkBusyMessage", "Please wait a moment and open your checkout link again."),
                ct);
        }

        var session = UcpCheckoutLink.ReadSessionId(dataProtection, token) is { } sessionId
            ? await protocolSessionStore.GetByIdAsync(sessionId, ct)
            : null;
        if (session == null || !session.StoreId.MatchesStoreScope(storeContext) ||
            (session.Status != ProtocolSessionStatuses.Completed && !AgentBasket.IsOpen(session)))
        {
            return await ShowInactiveAsync(settings, ct);
        }

        if (session.Status == ProtocolSessionStatuses.Completed)
        {
            return await ShowStatusAsync(
                settings,
                StatusCodes.Status410Gone,
                "already-completed",
                ("checkout.recoveryCompletedHeading", "This order has already been completed"),
                ("checkout.recoveryCompletedMessage", "Good news — the checkout associated with this link has already been completed."),
                ct);
        }

        // While the agent's payment is in progress the buyer must not be able to pay a second time.
        var isAgentPaying = session.Status == ProtocolSessionStatuses.CompleteInProgress &&
                            !await PaymentClaims.CanReleaseAsync(invoiceService, session, ct);
        var basket = isAgentPaying
            ? null
            : await checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = session.Id }, ct);
        if (basket == null)
        {
            return await ShowInactiveAsync(settings, ct);
        }

        await RememberOwnCartAsync(basket.Id, settings.Merchello.Cookies, ct);
        await HandOverAsync(basket, protocolSessionStore.DeserializeState(session), ct);

        foreach (var cookie in new[] { Core.Constants.Cookies.BasketId, AgentBasket.CheckoutCookie })
        {
            Response.Cookies.Append(
                StorefrontCookieHelper.ResolveCookieName(cookie, storeContext),
                basket.Id.ToString(),
                StorefrontCookieHelper.BuildAppendOptions(
                    settings.Merchello.Cookies,
                    HttpContext,
                    expires: DateTimeOffset.UtcNow.AddDays(7),
                    httpOnly: true));
        }

        return LocalRedirect(StoreRoutingHelper.BuildCheckoutUrl(HttpContext, "information"));
    }

    private async Task RememberOwnCartAsync(Guid agentBasketId, StorefrontCookieSettings cookies, CancellationToken ct)
    {
        var cookieName = StorefrontCookieHelper.ResolveCookieName(Core.Constants.Cookies.BasketId, storeContext);
        if (!Guid.TryParse(Request.Cookies[cookieName], out var currentId) || currentId == agentBasketId)
        {
            return;
        }

        var current = await checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = currentId }, ct);
        AgentBasket.RememberOwnCart(current, HttpContext, cookies, storeContext);
    }

    /// <summary>
    /// Fills in the checkout page. A delivery option that the buyer already chose in this browser stays.
    /// </summary>
    private async Task HandOverAsync(Basket basket, ProtocolSessionStateData state, CancellationToken ct)
    {
        var billing = basket.BillingAddress;
        var shipping = basket.ShippingAddress;
        await checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = basket.Id,
            Billing = billing,
            Shipping = shipping,
            SameAsBilling = string.IsNullOrWhiteSpace(shipping.AddressOne) ||
                            string.Equals(billing.AddressOne, shipping.AddressOne, StringComparison.OrdinalIgnoreCase),
            PreserveExistingMarketingPreference = true,
            HasExplicitMarketingPreference = false
        }, ct);

        var page = await checkoutSessionService.GetSessionAsync(basket.Id, ct);
        if (page.SelectedShippingOptions.Count == 0 && state.SelectedShippingOptions.Count > 0)
        {
            await checkoutSessionService.SaveShippingSelectionsAsync(new SaveSessionShippingSelectionsParameters
            {
                BasketId = basket.Id,
                Selections = state.SelectedShippingOptions,
                DeliveryDates = state.SelectedDeliveryDates,
                QuotedCosts = state.QuotedShippingCosts
            }, ct);
        }
    }

    private Task<IActionResult> ShowInactiveAsync(MerchelloStoreRuntimeSettings settings, CancellationToken ct) =>
        ShowStatusAsync(
            settings,
            StatusCodes.Status410Gone,
            "expired",
            ("checkout.agentLinkInactiveHeading", "This checkout link is no longer active"),
            ("checkout.agentLinkInactiveMessage", "The link has expired, or this checkout is being paid or was canceled. Ask your assistant for a new link, or return to the store."),
            ct);

    /// <summary>
    /// The page that a link shows when it opens nothing, in the layout and language of the shop.
    /// </summary>
    private async Task<IActionResult> ShowStatusAsync(
        MerchelloStoreRuntimeSettings settings,
        int httpStatus,
        string statusCode,
        (string Key, string Fallback) heading,
        (string Key, string Fallback) message,
        CancellationToken ct)
    {
        var culture = CultureInfo.CurrentUICulture.Name is { Length: > 0 } current ? current : "en";
        var strings = await checkoutLocalizationService.GetLocalizedStringsAsync(culture, ct);

        Response.StatusCode = httpStatus;
        return View(ResolveViewName("Checkout/RecoveryStatus", isMainPage: true), new CheckoutRecoveryStatusViewModel(
            settings.Checkout,
            settings.Merchello.Store,
            statusCode,
            Localize(heading),
            Localize(message))
        {
            Culture = culture,
            LocalizedStrings = strings,
            StoreKey = storeContext.IsDefaultStore || string.IsNullOrWhiteSpace(storeContext.CurrentStoreKey)
                ? null
                : storeContext.CurrentStoreKey,
            StoreHomeUrl = StoreRoutingHelper.ResolveSafeStoreHomeUrl(HttpContext, umbracoContextAccessor),
            CheckoutBaseUrl = StoreRoutingHelper.BuildCheckoutUrl(HttpContext),
            LayoutViewName = ResolveViewName("Checkout/_Layout", isMainPage: false)
        });

        string Localize((string Key, string Fallback) text) =>
            strings.TryGetValue(text.Key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : text.Fallback;
    }

    private string ResolveViewName(string logicalViewName, bool isMainPage) =>
        StoreRoutingHelper.ResolveStoreScopedCheckoutViewName(
            viewEngine,
            ControllerContext,
            logicalViewName,
            string.IsNullOrWhiteSpace(storeContext.CurrentStoreKey)
                ? Core.Constants.MultiStore.DefaultStoreKey
                : storeContext.CurrentStoreKey,
            isMainPage);
}
