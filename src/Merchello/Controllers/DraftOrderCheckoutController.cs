using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using System.Globalization;
using Umbraco.Cms.Api.Common.Attributes;

namespace Merchello.Controllers;

/// <summary>
/// Public storefront/hosted payment-link endpoints for Draft Orders (/api/merchello/checkout/draft/{token} and /checkout/draft/{token}).
/// </summary>
[ApiController]
[ApiExplorerSettings(GroupName = Core.Constants.StorefrontApiName)]
[MapToApi(Core.Constants.StorefrontApiName)]
public class DraftOrderCheckoutController(
    IDraftOrderService draftOrderService,
    ICheckoutService checkoutService,
    ICheckoutSessionService checkoutSessionService,
    LineItemFactory lineItemFactory,
    ICurrencyService currencyService,
    IOptions<MerchelloSettings> settings,
    IRateLimiter? rateLimiter = null,
    IExchangeRateCache? exchangeRateCache = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStorefrontContextService? storefrontContext = null,
    IStoreContext? storeContext = null,
    IInvoiceService? invoiceService = null) : ControllerBase
{
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);
    private const int MaxDraftLinkAttemptsPerMinute = 20;
    private const string PaymentInProgressError = "A payment for this draft order is already being processed.";

    [HttpGet("api/merchello/checkout/draft/{token}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status410Gone)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> GetDraftPreview(string token, CancellationToken ct = default)
    {
        if (!TryAcquireRateLimit("preview"))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "Too many requests. Please try again shortly." });
        }

        var draft = await draftOrderService.GetByTokenAsync(token, ct);
        if (draft == null)
        {
            return NotFound(new { error = "Payment link not found." });
        }

        var paymentState = draft.Status == DraftOrderStatus.Completed
            ? DraftOrderCheckoutPaymentState.Paid
            : await GetConvertedInvoicePaymentStateAsync(draft, ct);
        if (paymentState == DraftOrderCheckoutPaymentState.Paid)
        {
            return StatusCode(StatusCodes.Status410Gone, new { error = "This draft order has already been paid." });
        }

        if (paymentState == DraftOrderCheckoutPaymentState.PaymentInProgress)
        {
            return StatusCode(StatusCodes.Status410Gone, new { error = PaymentInProgressError });
        }

        if (draft.Status is DraftOrderStatus.Cancelled or DraftOrderStatus.Expired ||
            (draft.PaymentLinkExpiresAtUtc.HasValue && draft.PaymentLinkExpiresAtUtc.Value <= DateTime.UtcNow))
        {
            return StatusCode(StatusCodes.Status410Gone, new { error = "This payment link has expired." });
        }

        return Ok(new
        {
            draftOrderId = draft.Id,
            draftNumber = draft.DraftNumber,
            currencyCode = draft.CurrencyCode,
            currencySymbol = draft.CurrencySymbol,
            subTotal = draft.SubTotal,
            discountAmount = draft.DiscountAmount,
            shippingAmount = draft.ShippingAmount,
            tax = draft.Tax,
            total = draft.Total,
            formattedTotal = currencyService.FormatWithSymbol(draft.Total, draft.CurrencySymbol),
            expiresAtUtc = draft.PaymentLinkExpiresAtUtc,
            landingUrl = ResolveSafeLocalRedirect(draft.PaymentLinkLandingUrl),
            lineItems = draft.LineItems.OrderBy(li => li.SortOrder).Select(li => new
            {
                li.Name,
                li.Sku,
                li.Quantity,
                li.UnitPrice,
                lineTotal = currencyService.Round(li.UnitPrice * li.Quantity, draft.CurrencyCode)
            }).ToList()
        });
    }

    [HttpPost("api/merchello/checkout/draft/{token}/start")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status410Gone)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> StartDraftCheckout(string token, CancellationToken ct = default)
    {
        if (!TryAcquireRateLimit("start"))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "Too many requests. Please try again shortly." });
        }

        var draft = await draftOrderService.GetByTokenAsync(token, ct);
        if (draft == null)
        {
            return NotFound(new { error = "Payment link not found." });
        }

        if (draft.Status is DraftOrderStatus.Completed or DraftOrderStatus.Cancelled or DraftOrderStatus.Expired ||
            (draft.PaymentLinkExpiresAtUtc.HasValue && draft.PaymentLinkExpiresAtUtc.Value <= DateTime.UtcNow))
        {
            return StatusCode(StatusCodes.Status410Gone, new { error = "This payment link is no longer active." });
        }

        switch (await GetConvertedInvoicePaymentStateAsync(draft, ct))
        {
            case DraftOrderCheckoutPaymentState.Paid:
                return StatusCode(StatusCodes.Status410Gone, new { error = "This payment link is no longer active." });
            case DraftOrderCheckoutPaymentState.PaymentInProgress:
                return StatusCode(StatusCodes.Status410Gone, new { error = PaymentInProgressError });
        }

        var redirectUrl = ResolveSafeLocalRedirect(draft.PaymentLinkLandingUrl);

        // Reuse an active basket already bound to this draft to prevent duplicate baskets on link prefetch/reload
        var existingBasket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (existingBasket != null &&
            existingBasket.GetProtectedExtendedData().TryGetValue(Core.Constants.ExtendedDataKeys.DraftOrderId, out var existingDraftId) &&
            string.Equals(existingDraftId, draft.Id.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            return Ok(new { success = true, basketId = existingBasket.Id, redirectUrl });
        }

        var runtime = storeSettingsService != null
            ? await storeSettingsService.GetRuntimeSettingsAsync(ct)
            : null;
        var storeCurrencyCode = !string.IsNullOrWhiteSpace(draft.StoreCurrencyCode)
            ? draft.StoreCurrencyCode
            : runtime?.Merchello.StoreCurrencyCode ?? settings.Value.StoreCurrencyCode;
        var isMultiCurrency = !string.Equals(draft.CurrencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase);

        decimal presentmentToStoreRate = 1m;
        if (isMultiCurrency)
        {
            var rate = exchangeRateCache != null
                ? await exchangeRateCache.GetRateAsync(draft.CurrencyCode, storeCurrencyCode, ct)
                : null;
            if (rate is not > 0m)
            {
                return StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    new { error = $"Unable to start checkout: no exchange rate is available for {draft.CurrencyCode} to {storeCurrencyCode}." });
            }

            presentmentToStoreRate = rate.Value;
        }

        decimal ToStoreAmount(decimal presentmentAmount) =>
            isMultiCurrency
                ? currencyService.Round(presentmentAmount * presentmentToStoreRate, storeCurrencyCode)
                : presentmentAmount;

        var basket = checkoutService.CreateBasket(draft.CurrencyCode, draft.CurrencySymbol, draft.CustomerId);
        basket.BillingAddress = draft.BillingAddress;
        basket.ShippingAddress = draft.ShippingSameAsBilling ? draft.BillingAddress : draft.ShippingAddress;
        var storeShippingAmount = ToStoreAmount(draft.ShippingAmount);
        var draftProtected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Core.Constants.ExtendedDataKeys.DraftOrderId] = draft.Id.ToString(),
            [Core.Constants.ExtendedDataKeys.DraftOrderNumber] = draft.DraftNumber,
            [Core.Constants.ExtendedDataKeys.DraftCurrencyCode] = draft.CurrencyCode,
            [Core.Constants.ExtendedDataKeys.DraftPricesLocked] = "true",
            [Core.Constants.ExtendedDataKeys.DraftShippingAmount] = storeShippingAmount.ToString("G29", CultureInfo.InvariantCulture),
            // Persist explicit true/false so merchant taxable quotes (TaxExempt=false) are never overridden by customer.TaxExempt
            [Core.Constants.ExtendedDataKeys.IsTaxExempt] = draft.TaxExempt ? "true" : "false"
        };
        basket.SetProtectedExtendedData(draftProtected);

        foreach (var item in draft.LineItems.OrderBy(li => li.SortOrder))
        {
            var storeUnitPrice = ToStoreAmount(item.UnitPrice);
            var storeCost = ToStoreAmount(item.Cost);
            var li = LineItemFactory.CreateCustomLineItem(
                Guid.Empty,
                item.Name,
                item.Sku ?? $"DRAFT-{item.SortOrder + 1}",
                storeUnitPrice,
                storeCost,
                item.Quantity,
                item.IsTaxable,
                item.TaxRate);
            li.ProductId = item.ProductId;
            li.LineItemType = item.LineItemType;
            li.TaxGroupId = item.TaxGroupId;
            if (isMultiCurrency)
            {
                li.PresentmentUnitPriceOverride = item.UnitPrice;
                li.ExtendedData[Core.Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency] = draft.CurrencyCode;
            }

            li.ExtendedData[Core.Constants.ExtendedDataKeys.DraftOrderId] = draft.Id.ToString();
            li.ExtendedData[Core.Constants.ExtendedDataKeys.DraftOrderNumber] = draft.DraftNumber;
            basket.LineItems.Add(li);
        }

        if (draft.DiscountAmount > 0m)
        {
            basket.LineItems.Add(lineItemFactory.CreateDiscountLineItem(
                draft.DiscountDescription ?? "Quote Discount",
                $"DRAFT-DISC-{draft.DraftNumber}",
                -ToStoreAmount(draft.DiscountAmount)));
        }

        await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = basket.ShippingAddress.CountryCode,
            RegionCode = basket.ShippingAddress.CountyState?.RegionCode,
            ShippingAmountOverride = storeShippingAmount
        }, ct);

        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket }, ct);
        await checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = basket.Id,
            Billing = basket.BillingAddress,
            Shipping = basket.ShippingAddress,
            SameAsBilling = draft.ShippingSameAsBilling
        }, ct);

        // Align storefront cookies to the quoted draft order's currency and shipping country
        if (storefrontContext != null)
        {
            if (!string.IsNullOrWhiteSpace(basket.ShippingAddress.CountryCode))
            {
                storefrontContext.SetShippingCountry(
                    basket.ShippingAddress.CountryCode,
                    basket.ShippingAddress.CountyState?.RegionCode);
            }

            if (!string.IsNullOrWhiteSpace(draft.CurrencyCode))
            {
                storefrontContext.SetCurrency(draft.CurrencyCode);
            }
        }

        Response.Cookies.Append(
            StorefrontCookieHelper.ResolveCookieName(Core.Constants.Cookies.BasketId, storeContext),
            basket.Id.ToString(),
            StorefrontCookieHelper.BuildAppendOptions(
                settings.Value.Cookies,
                HttpContext,
                expires: DateTimeOffset.UtcNow.AddDays(7),
                httpOnly: true));

        return Ok(new { success = true, basketId = basket.Id, redirectUrl });
    }

    [HttpGet("checkout/draft/{token}")]
    [HttpGet("{storePrefix}/checkout/draft/{token}")]
    [HttpGet("{storePrefix1}/{storePrefix2}/checkout/draft/{token}")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> HostedDraftLanding(string token, CancellationToken ct = default)
    {
        if (!settings.Value.EnableCheckout || !MatchesActiveStorePrefix())
        {
            return NotFound();
        }

        var startResult = await StartDraftCheckout(token, ct);
        if (startResult is OkObjectResult ok && ok.Value != null)
        {
            var redirectProp = ok.Value.GetType().GetProperty("redirectUrl")?.GetValue(ok.Value)?.ToString();
            return LocalRedirect(ResolveSafeLocalRedirect(redirectProp));
        }

        return startResult;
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

    private string ResolveSafeLocalRedirect(string? candidate)
    {
        var defaultCheckoutUrl = StoreRoutingHelper.BuildCheckoutUrl(HttpContext);
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return defaultCheckoutUrl;
        }

        var trimmed = candidate.Trim();
        // Reject protocol-relative ("//evil.com"), backslash ("/\evil.com"), or absolute URLs
        if (trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.StartsWith("/\\", StringComparison.Ordinal) ||
            !trimmed.StartsWith("/", StringComparison.Ordinal))
        {
            return defaultCheckoutUrl;
        }

        if (Url != null && !Url.IsLocalUrl(trimmed))
        {
            return defaultCheckoutUrl;
        }

        return StoreRoutingHelper.ApplyStorePrefixToCheckoutPath(HttpContext, trimmed) ?? defaultCheckoutUrl;
    }

    private async Task<DraftOrderCheckoutPaymentState> GetConvertedInvoicePaymentStateAsync(DraftOrder draft, CancellationToken ct)
    {
        var convertedInvoice = draft.ConvertedInvoiceId.HasValue && invoiceService != null
            ? await invoiceService.GetInvoiceAsync(draft.ConvertedInvoiceId.Value, ct)
            : null;
        return draftOrderService.GetConvertedInvoicePaymentState(convertedInvoice);
    }

    private bool TryAcquireRateLimit(string bucket)
    {
        if (rateLimiter == null)
        {
            return true;
        }

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var res = rateLimiter.TryAcquire($"draft-link:{bucket}:{ip}", MaxDraftLinkAttemptsPerMinute, RateLimitWindow);
        return res.IsAllowed;
    }
}
