using System.Globalization;
using Merchello.Core;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Models;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Umbraco.Cms.Core.Web;

namespace Merchello.Filters;

/// <summary>
/// People open these links from an e-mail. A browser gets a refusal as a page of the shop, with the same status code;
/// every other caller keeps the JSON answer.
/// </summary>
internal sealed class LinkStatusPageFilter(
    bool isDownload,
    IMerchelloStoreSettingsService storeSettingsService,
    ICheckoutLocalizationService localizationService,
    IStoreContext storeContext,
    ICompositeViewEngine viewEngine,
    IModelMetadataProvider modelMetadataProvider,
    IUmbracoContextAccessor umbracoContextAccessor) : IAsyncResultFilter
{
    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        if (context.Result is ObjectResult or StatusCodeResult &&
            context.Result is IStatusCodeActionResult { StatusCode: >= 400 and var statusCode } &&
            context.HttpContext.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase))
        {
            context.Result = await CreatePageAsync(context, statusCode);
        }

        await next();
    }

    private async Task<ViewResult> CreatePageAsync(ResultExecutingContext context, int statusCode)
    {
        var httpContext = context.HttpContext;
        httpContext.Response.Headers.CacheControl = "no-store";
        httpContext.Response.Headers["Referrer-Policy"] = "no-referrer";
        httpContext.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";

        var settings = await storeSettingsService.GetRuntimeSettingsAsync(httpContext.RequestAborted);
        var culture = CultureInfo.CurrentUICulture.Name is { Length: > 0 } current ? current : "en";
        var strings = await localizationService.GetLocalizedStringsAsync(culture, httpContext.RequestAborted);
        var (heading, message) = isDownload ? DescribeDownload(statusCode) : DescribePaymentLink(statusCode);
        var needsSignIn = isDownload && statusCode == StatusCodes.Status401Unauthorized;

        return new ViewResult
        {
            StatusCode = statusCode,
            ViewName = ResolveViewName("Checkout/RecoveryStatus", isMainPage: true),
            ViewData = new ViewDataDictionary<CheckoutRecoveryStatusViewModel>(modelMetadataProvider, new ModelStateDictionary())
            {
                Model = new CheckoutRecoveryStatusViewModel(
                    settings.Checkout,
                    settings.Merchello.Store,
                    "unavailable",
                    Localize(heading),
                    Localize(message))
                {
                    Culture = culture,
                    LocalizedStrings = strings,
                    StoreKey = storeContext.IsDefaultStore || string.IsNullOrWhiteSpace(storeContext.CurrentStoreKey)
                        ? null
                        : storeContext.CurrentStoreKey,
                    StoreHomeUrl = StoreRoutingHelper.ResolveSafeStoreHomeUrl(httpContext, umbracoContextAccessor),
                    CheckoutBaseUrl = StoreRoutingHelper.BuildCheckoutUrl(httpContext),
                    LayoutViewName = ResolveViewName("Checkout/_Layout", isMainPage: false),
                    // The same page that the e-mail calls "My Downloads"
                    SignInUrl = needsSignIn ? $"{StoreRoutingHelper.GetStashedPathPrefix(httpContext)}/account?tab=downloads" : null
                }
            }
        };

        string Localize((string Key, string Fallback) text) =>
            strings.TryGetValue(text.Key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : text.Fallback;

        string ResolveViewName(string logicalViewName, bool isMainPage) =>
            StoreRoutingHelper.ResolveStoreScopedCheckoutViewName(
                viewEngine,
                context,
                logicalViewName,
                string.IsNullOrWhiteSpace(storeContext.CurrentStoreKey)
                    ? Constants.MultiStore.DefaultStoreKey
                    : storeContext.CurrentStoreKey,
                isMainPage);
    }

    private static ((string Key, string Fallback) Heading, (string Key, string Fallback) Message) DescribePaymentLink(int statusCode) =>
        statusCode switch
        {
            StatusCodes.Status410Gone => (
                ("checkout.agentLinkInactiveHeading", "This checkout link is no longer active"),
                ("checkout.paymentLinkInactiveMessage", "The order has been paid or cancelled, or the link has expired. Contact us if you still want to pay.")),
            StatusCodes.Status429TooManyRequests => (
                ("checkout.recoveryRateLimitedHeading", "Too many attempts"),
                ("checkout.agentLinkBusyMessage", "Please wait a moment and open your checkout link again.")),
            StatusCodes.Status404NotFound => (
                ("checkout.paymentLinkNotFoundHeading", "We can't open this payment link"),
                ("checkout.paymentLinkNotFoundMessage", "Check that you opened the complete link from your email. The order may also have been paid or cancelled already. Contact us if you need help.")),
            _ => (
                ("checkout.paymentLinkNotFoundHeading", "We can't open this payment link"),
                ("checkout.agentLinkBusyMessage", "Please wait a moment and open your checkout link again."))
        };

    private static ((string Key, string Fallback) Heading, (string Key, string Fallback) Message) DescribeDownload(int statusCode) =>
        statusCode switch
        {
            StatusCodes.Status401Unauthorized => (
                ("checkout.downloadSignInHeading", "Sign in to download your file"),
                ("checkout.downloadSignInMessage", "Sign in with the account you ordered with, then open the link in your email again.")),
            >= 500 => (
                ("checkout.downloadUnavailableHeading", "This download isn't available"),
                ("checkout.downloadLaterMessage", "The file can't be downloaded right now. Please try again later.")),
            _ => (
                ("checkout.downloadUnavailableHeading", "This download isn't available"),
                ("checkout.downloadUnavailableMessage", "The link may have expired, reached its download limit or belong to another account, or your order is still being checked. Contact us if you need help."))
        };
}
