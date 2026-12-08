using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Routing;

namespace Merchello.Routing;

/// <summary>
/// Content finder that intercepts /checkout/* URLs (and configured RecoveryUrlBase paths)
/// and creates virtual IPublishedContent for checkout steps.
/// Registered after Umbraco's default ContentFinderByUrl so Umbraco content is checked first.
/// </summary>
public class CheckoutContentFinder(
    ILogger<CheckoutContentFinder> logger,
    IOptions<AbandonedCheckoutSettings>? abandonedCheckoutOptions = null) : IContentFinder
{
    private const string CheckoutPrefix = "checkout";

    /// <summary>
    /// Attempts to find content for the request by matching checkout URLs.
    /// </summary>
    public Task<bool> TryFindContent(IPublishedRequestBuilder request)
    {
        var path = request.AbsolutePathDecoded.Trim('/');
        if (string.IsNullOrEmpty(path))
        {
            return Task.FromResult(false);
        }

        // Allow custom relative RecoveryUrlBase paths (e.g., /cart/recover/{token}) to route to MerchelloCheckoutController
        var isCustomRecoveryPath = IsMatchingCustomRecoveryBase(path);

        // Check if path starts with "checkout"
        if (!isCustomRecoveryPath &&
            !path.Equals(CheckoutPrefix, StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWith($"{CheckoutPrefix}/", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(false);
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

        // Parse the checkout step from the URL
        var step = isCustomRecoveryPath ? CheckoutStep.Information : ParseCheckoutStep(segments);
        Guid? invoiceId = null;

        // For confirmation and post-purchase steps, extract the invoice ID from the URL
        // e.g., /checkout/confirmation/{invoiceId} or /checkout/post-purchase/{invoiceId}
        if ((step == CheckoutStep.Confirmation || step == CheckoutStep.PostPurchase) && segments.Length > 2)
        {
            if (Guid.TryParse(segments[2], out var id))
            {
                invoiceId = id;
            }
        }

        var checkoutPage = new MerchelloCheckoutPage(step, invoiceId);
        request.SetPublishedContent(checkoutPage);

        logger.LogDebug("Resolved checkout step: {Step}, InvoiceId: {InvoiceId}", step, invoiceId);

        return Task.FromResult(true);
    }

    private bool IsMatchingCustomRecoveryBase(string normalizedPath)
    {
        var configured = abandonedCheckoutOptions?.Value.RecoveryUrlBase;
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
