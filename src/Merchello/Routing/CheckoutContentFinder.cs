using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Web;

namespace Merchello.Routing;

/// <summary>
/// Content finder that intercepts /checkout/* (and store-prefixed /{storePrefix}/checkout/*)
/// as well as configured RecoveryUrlBase paths, creating virtual IPublishedContent for checkout steps.
/// Registered after Umbraco's default ContentFinderByUrl so Umbraco content is checked first.
/// </summary>
public class CheckoutContentFinder(
    ILogger<CheckoutContentFinder> logger,
    IOptions<AbandonedCheckoutSettings>? abandonedCheckoutOptions = null,
    IServiceScopeFactory? scopeFactory = null,
    IHttpContextAccessor? httpContextAccessor = null,
    IUmbracoContextAccessor? umbracoContextAccessor = null) : IContentFinder
{
    private const string CheckoutPrefix = "checkout";

    /// <summary>
    /// Attempts to find content for the request by matching checkout URLs.
    /// </summary>
    public async Task<bool> TryFindContent(IPublishedRequestBuilder request)
    {
        var rawPath = request.AbsolutePathDecoded.Trim('/');
        if (string.IsNullOrEmpty(rawPath))
        {
            return false;
        }

        string storePathPrefix = string.Empty;
        var path = rawPath;
        string? configuredRecoveryBase = null;

        if (scopeFactory != null)
        {
            using var scope = scopeFactory.CreateScope();
            var multiStoreService = scope.ServiceProvider.GetService<IMerchelloMultiStoreService>();
            var storeContext = scope.ServiceProvider.GetService<IStoreContext>();
            var (_, _, resolvedPrefix) = await StoreRoutingHelper.ResolveForContentFinderAsync(
                request,
                httpContextAccessor?.HttpContext,
                umbracoContextAccessor,
                multiStoreService,
                storeContext);
            storePathPrefix = resolvedPrefix;
            path = StoreRoutingHelper.StripPathPrefix(rawPath, storePathPrefix);

            if (!string.IsNullOrEmpty(path) && !IsStandardCheckoutPath(path))
            {
                var storeSettingsService = scope.ServiceProvider.GetService<IMerchelloStoreSettingsService>();
                if (storeSettingsService != null)
                {
                    try
                    {
                        var runtimeSettings = storeSettingsService.TryGetCachedRuntimeSettings()
                            ?? await storeSettingsService.GetRuntimeSettingsAsync();
                        configuredRecoveryBase = runtimeSettings?.AbandonedCheckout.RecoveryUrlBase;
                    }
                    catch (Exception ex) when (StartupStepGuard.IsMissingTableException(ex))
                    {
                        // Startup before migrations: fall back to static options below
                    }
                }
            }
        }
        else if (request.Domain?.Uri != null)
        {
            storePathPrefix = StoreRoutingHelper.NormalizePathPrefix(request.Domain.Uri.AbsolutePath);
            path = StoreRoutingHelper.StripPathPrefix(rawPath, storePathPrefix);
        }

        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(configuredRecoveryBase))
        {
            configuredRecoveryBase = abandonedCheckoutOptions?.Value.RecoveryUrlBase;
        }

        // Allow custom relative RecoveryUrlBase paths (e.g., /cart/recover/{token}) to route to MerchelloCheckoutController
        var isStandardCheckoutPath = IsStandardCheckoutPath(path);
        var isCustomRecoveryPath = !isStandardCheckoutPath &&
            (IsMatchingCustomRecoveryBase(path, configuredRecoveryBase) ||
             (!string.IsNullOrEmpty(storePathPrefix) && IsMatchingCustomRecoveryBase(rawPath, configuredRecoveryBase)));

        // Check if path starts with "checkout" or matches a custom recovery base
        if (!isCustomRecoveryPath && !isStandardCheckoutPath)
        {
            return false;
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

        // Exclude dedicated MVC/API checkout sub-routes handled by attribute-routed controllers so
        // store-prefixed paths (e.g. /eu/checkout/reset-password, /eu/checkout/draft/{token},
        // /eu/checkout/recovery/unsubscribe) are never swallowed as CheckoutStep.Information.
        if (!isCustomRecoveryPath && segments.Length > 1 && IsDedicatedControllerSubRoute(segments))
        {
            return false;
        }

        // Parse the checkout step from the URL
        var step = isCustomRecoveryPath ? CheckoutStep.Information : ParseCheckoutStep(segments);
        Guid? invoiceId = null;

        // For confirmation and post-purchase steps, extract the invoice ID from the URL
        // e.g., /checkout/confirmation/{invoiceId} or /uk/checkout/post-purchase/{invoiceId}
        if ((step == CheckoutStep.Confirmation || step == CheckoutStep.PostPurchase) && segments.Length > 2)
        {
            if (Guid.TryParse(segments[2], out var id))
            {
                invoiceId = id;
            }
        }

        var checkoutPage = new MerchelloCheckoutPage(
            step,
            invoiceId,
            string.IsNullOrEmpty(storePathPrefix) ? null : storePathPrefix);
        request.SetPublishedContent(checkoutPage);

        logger.LogDebug("Resolved checkout step: {Step}, InvoiceId: {InvoiceId}, StorePrefix: {StorePrefix}", step, invoiceId, storePathPrefix);

        return true;
    }

    private static bool IsStandardCheckoutPath(string normalizedPath) =>
        normalizedPath.Equals(CheckoutPrefix, StringComparison.OrdinalIgnoreCase) ||
        normalizedPath.StartsWith($"{CheckoutPrefix}/", StringComparison.OrdinalIgnoreCase);

    private static bool IsMatchingCustomRecoveryBase(string normalizedPath, string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return false;
        }

        var trimmed = configured.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absoluteUri))
        {
            trimmed = absoluteUri.AbsolutePath;
        }

        var basePrefix = trimmed.Trim('/');
        if (string.IsNullOrEmpty(basePrefix) ||
            basePrefix.StartsWith($"{CheckoutPrefix}/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return normalizedPath.StartsWith($"{basePrefix}/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDedicatedControllerSubRoute(string[] segments)
    {
        var second = segments[1];
        if (second.Equals("reset-password", StringComparison.OrdinalIgnoreCase) ||
            second.Equals("draft", StringComparison.OrdinalIgnoreCase) ||
            second.Equals("refund-policy", StringComparison.OrdinalIgnoreCase) ||
            second.Equals("shipping-policy", StringComparison.OrdinalIgnoreCase) ||
            second.Equals("order-status", StringComparison.OrdinalIgnoreCase) ||
            second.Equals("order-lookup", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return second.Equals("recovery", StringComparison.OrdinalIgnoreCase) &&
               segments.Length > 2 &&
               segments[2].Equals("unsubscribe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parses the checkout step from URL segments.
    /// </summary>
    private static CheckoutStep ParseCheckoutStep(string[] segments)
    {
        // Default to Information if just /checkout
        if (segments.Length <= 1)
        {
            return CheckoutStep.Information;
        }

        var stepSegment = segments[1].ToLowerInvariant();

        return stepSegment switch
        {
            "information" => CheckoutStep.Information,
            "shipping" => CheckoutStep.Shipping,
            "payment" => CheckoutStep.Payment,
            "confirmation" => CheckoutStep.Confirmation,
            "post-purchase" => CheckoutStep.PostPurchase,
            "postpurchase" => CheckoutStep.PostPurchase,
            "return" => CheckoutStep.PaymentReturn,
            "cancel" => CheckoutStep.PaymentCancelled,
            _ => CheckoutStep.Information // Default to information for unknown steps
        };
    }
}
