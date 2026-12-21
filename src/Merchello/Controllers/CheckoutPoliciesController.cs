using System.Globalization;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Extensions;
using Merchello.Models;
using Merchello.Routing;
using Merchello.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.Controllers;

/// <summary>
/// MVC controller for standalone checkout policy pages backed by Store Settings &gt; Policies rich text content
/// (with partial view fallback for store overrides).
/// Disabled automatically when <see cref="MerchelloSettings.EnableCheckout"/> is false.
/// </summary>
public class CheckoutPoliciesController(
    IMerchelloStoreSettingsService storeSettingsService,
    IRichTextRenderer richTextRenderer,
    ILogger<CheckoutPoliciesController> logger,
    IOptions<MerchelloSettings>? merchelloSettings = null,
    ICheckoutLocalizationService? checkoutLocalizationService = null) : Controller
{
    /// <summary>
    /// Renders the Refund Policy page.
    /// </summary>
    [HttpGet("checkout/refund-policy")]
    [HttpGet("{storePrefix}/checkout/refund-policy")]
    [HttpGet("{storePrefix1}/{storePrefix2}/checkout/refund-policy")]
    public Task<IActionResult> RefundPolicy(CancellationToken ct = default) =>
        RenderPolicyPageAsync(
            policyKey: "refund-policy",
            titleLocalizationKey: "checkout.refundPolicy",
            fallbackTitle: "Refund Policy",
            fallbackPartialName: "Checkout/RefundPolicy",
            selectContent: policies => policies.RefundPolicyContent,
            routePrefix: ResolveRoutePrefix(),
            ct: ct);

    /// <summary>
    /// Renders the Shipping Policy page.
    /// </summary>
    [HttpGet("checkout/shipping-policy")]
    [HttpGet("{storePrefix}/checkout/shipping-policy")]
    [HttpGet("{storePrefix1}/{storePrefix2}/checkout/shipping-policy")]
    public Task<IActionResult> ShippingPolicy(CancellationToken ct = default) =>
        RenderPolicyPageAsync(
            policyKey: "shipping-policy",
            titleLocalizationKey: "checkout.shippingPolicy",
            fallbackTitle: "Shipping Policy",
            fallbackPartialName: "Checkout/ShippingPolicy",
            selectContent: policies => policies.ShippingPolicyContent,
            routePrefix: ResolveRoutePrefix(),
            ct: ct);

    private string ResolveRoutePrefix()
    {
        var values = RouteData?.Values;
        if (values == null)
        {
            return string.Empty;
        }

        var prefix1 = values.TryGetValue("storePrefix1", out var p1) ? p1?.ToString() : null;
        var prefix2 = values.TryGetValue("storePrefix2", out var p2) ? p2?.ToString() : null;
        if (!string.IsNullOrWhiteSpace(prefix1) && !string.IsNullOrWhiteSpace(prefix2))
        {
            return StoreRoutingHelper.NormalizePathPrefix($"/{prefix1}/{prefix2}");
        }

        var prefix = values.TryGetValue("storePrefix", out var p) ? p?.ToString() : null;
        return StoreRoutingHelper.NormalizePathPrefix(prefix);
    }

    private async Task<IActionResult> RenderPolicyPageAsync(
        string policyKey,
        string titleLocalizationKey,
        string fallbackTitle,
        string fallbackPartialName,
        Func<Core.Settings.Models.MerchelloStorePoliciesSettings, string?> selectContent,
        string routePrefix,
        CancellationToken ct)
    {
        if (merchelloSettings?.Value.EnableCheckout == false)
        {
            return NotFound();
        }

        // Prevent arbitrary 1- or 2-segment URLs from hijacking Umbraco CMS pages via wildcard routes
        var stashedPrefix = StoreRoutingHelper.GetStashedPathPrefix(HttpContext);
        if (!string.IsNullOrEmpty(routePrefix) &&
            !string.Equals(routePrefix, stashedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return NotFound();
        }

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
        string? renderedHtml = null;
        var richTextJson = selectContent(runtimeSettings.Policies);
        if (!string.IsNullOrWhiteSpace(richTextJson))
        {
            try
            {
                var rendered = await richTextRenderer.RenderAsync(richTextJson);
                var htmlString = CheckoutCssHelper.SanitizePolicyHtml(rendered.ToHtmlString());
                if (!string.IsNullOrWhiteSpace(htmlString))
                {
                    renderedHtml = htmlString;
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to render policy rich text content for {PolicyKey}.", policyKey);
            }
        }

        var viewModel = new CheckoutPolicyPageViewModel
        {
            PolicyKey = policyKey,
            TitleLocalizationKey = titleLocalizationKey,
            FallbackTitle = fallbackTitle,
            RenderedHtml = renderedHtml,
            FallbackPartialName = fallbackPartialName,
            CheckoutSettings = runtimeSettings.Checkout,
            StoreSettings = runtimeSettings.Merchello.Store,
            Culture = culture,
            IsRightToLeft = isRtl,
            LocalizedStrings = localizedStrings,
            CheckoutBaseUrl = StoreRoutingHelper.BuildCheckoutUrl(HttpContext),
            StoreHomeUrl = StoreRoutingHelper.BuildStoreHomeUrl(HttpContext)
        };

        return View("Checkout/PolicyPage", viewModel);
    }
}
