using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.DraftOrders.Helpers;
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
using Merchello.Filters;
using Merchello.Routing;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using System.Globalization;
using System.Text.Encodings.Web;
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
    private const string PaymentElsewhereError =
        "A payment for this order was started in another browser and isn't confirmed yet. Please go on in that browser, or contact the store.";
    private const string PaymentInProgressError = "A payment for this draft order is already being processed.";

    [HttpGet("api/merchello/checkout/draft/{token}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status410Gone)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> GetDraftPreview(string token, CancellationToken ct = default)
    {
        ApplySensitiveTokenHeaders();

        if (!TryAcquireRateLimit("preview"))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "Too many requests. Please try again shortly." });
        }

        var draft = await draftOrderService.GetByTokenAsync(token, ct);
        if (draft == null)
        {
            return NotFound(new { error = "Payment link not found." });
        }

        var earlierPayment = await GetEarlierPaymentAsync(draft, ct);
        if (draft.Status == DraftOrderStatus.Completed || earlierPayment.IsPaid)
        {
            return StatusCode(StatusCodes.Status410Gone, new { error = "This draft order has already been paid." });
        }

        if (earlierPayment.Hold is { CanPayAnotherWay: false } hold)
        {
            return PaymentHeld(hold);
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
        ApplySensitiveTokenHeaders();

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

        var earlierPayment = await GetEarlierPaymentAsync(draft, ct);
        if (earlierPayment.IsPaid)
        {
            return StatusCode(StatusCodes.Status410Gone, new { error = "This payment link is no longer active." });
        }

        if (earlierPayment.Hold is { CanPayAnotherWay: false } hold)
        {
            return PaymentHeld(hold);
        }

        var redirectUrl = ResolveSafeLocalRedirect(draft.PaymentLinkLandingUrl);

        // While an earlier payment is unclear, only the browser that made it goes on, in the basket it was made from. That
        // basket knows about the payment, so the shopper gets the warning and one payment cannot become two. It also holds
        // what the buyer typed, so nobody else who has the link may see or change it.
        var heldBasketId = earlierPayment.Hold != null ? earlierPayment.BasketId : null;
        var existingBasket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
        if (heldBasketId.HasValue && !await IsBasketOfThisBrowserAsync(heldBasketId.Value, existingBasket, ct))
        {
            return StatusCode(StatusCodes.Status410Gone, new { error = PaymentElsewhereError });
        }

        QuotedBasket.RememberOwnCart(existingBasket, HttpContext, settings.Value.Cookies, storeContext);
        if (!QuotedBasket.IsQuoteFor(existingBasket, draft.Id) || (heldBasketId.HasValue && existingBasket!.Id != heldBasketId))
        {
            existingBasket = heldBasketId.HasValue
                ? await checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = heldBasketId.Value }, ct)
                : null;
        }

        // What the buyer entered stays, unless staff changed that address in the draft since. The basket is only reused
        // while its quote revision still matches the draft order; after staff changed it, it is made again.
        CheckoutSession? entered = null;
        var addresses = (
            Billing: QuoteBuyer.Copy(draft.BillingAddress),
            Delivery: QuoteBuyer.Copy(QuoteBuyer.GetDelivery(draft)),
            IsSameAsBilling: draft.ShippingSameAsBilling);
        if ((existingBasket?.Id ?? heldBasketId) is { } enteredBasketId)
        {
            entered = await checkoutSessionService.GetSessionAsync(enteredBasketId, ct) ?? new CheckoutSession { BasketId = enteredBasketId };
            if (existingBasket != null || QuoteBuyer.IsIn(entered))
            {
                addresses = QuoteBuyer.Choose(draft, existingBasket, entered);
            }
        }

        if (existingBasket != null)
        {
            if (existingBasket.GetProtectedExtendedData().ContainsKey(Core.Constants.ExtendedDataKeys.DraftOrderQuoteRevision) &&
                DraftOrderQuoteFingerprint.BasketMatchesDraftQuote(existingBasket, draft))
            {
                if (QuotedBasket.GetTerms(existingBasket) is { } terms)
                {
                    QuotedBasket.SetTerms(existingBasket, terms.WithAddressesOf(draft));
                }

                existingBasket.BillingAddress = addresses.Billing;
                existingBasket.ShippingAddress = addresses.Delivery;

                // The exchange rate may have changed since
                await CalculateAndSaveAsync(existingBasket, ct);
                await OpenBasketAsync(existingBasket, draft, addresses.IsSameAsBilling, ct);
                return Ok(new { success = true, basketId = existingBasket.Id, redirectUrl });
            }

            await checkoutService.DeleteBasket(existingBasket.Id, ct);
            HttpContext?.Items.Remove("merchello:Basket");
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
        basket.Id = heldBasketId ?? basket.Id;
        basket.BillingAddress = addresses.Billing;
        basket.ShippingAddress = addresses.Delivery;
        var draftProtected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Core.Constants.ExtendedDataKeys.DraftOrderId] = draft.Id.ToString(),
            [Core.Constants.ExtendedDataKeys.DraftOrderNumber] = draft.DraftNumber,
            [Core.Constants.ExtendedDataKeys.DraftOrderQuoteRevision] = DraftOrderQuoteFingerprint.Compute(draft),
            [Core.Constants.ExtendedDataKeys.DraftCurrencyCode] = draft.CurrencyCode,
            [Core.Constants.ExtendedDataKeys.DraftPricesLocked] = "true",
            [Core.Constants.ExtendedDataKeys.DraftShippingAmount] = ToStoreAmount(draft.ShippingAmount).ToString("G29", CultureInfo.InvariantCulture),
            // Persist explicit true/false so merchant taxable quotes (TaxExempt=false) are never overridden by customer.TaxExempt
            [Core.Constants.ExtendedDataKeys.IsTaxExempt] = draft.TaxExempt ? "true" : "false"
        };
        basket.SetProtectedExtendedData(draftProtected);
        QuotedBasket.SetTerms(basket, draft, runtime?.Merchello ?? settings.Value, presentmentToStoreRate);

        Dictionary<Guid, LineItem> madeLines = [];
        foreach (var item in draft.LineItems.OrderBy(li => li.SortOrder))
        {
            var storeUnitPrice = ToStoreAmount(item.UnitPrice);
            var storeCost = DraftLineFacts.GetStoreCost(draft, item) ?? ToStoreAmount(item.Cost);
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
            li.CopyPricesIncludeTaxFrom(item);
            if (item.ExtendedData.TryGetValue(Core.Constants.ExtendedDataKeys.IsDigital, out var isDigital))
            {
                li.ExtendedData[Core.Constants.ExtendedDataKeys.IsDigital] = isDigital;
            }

            if (item.LineItemType == LineItemType.Addon)
            {
                li.ExtendedData[Core.Constants.ExtendedDataKeys.CostAdjustment] = storeCost;
            }

            if (isMultiCurrency)
            {
                li.PresentmentUnitPriceOverride = item.UnitPrice;
                li.ExtendedData[Core.Constants.ExtendedDataKeys.PresentmentPriceOverrideCurrency] = draft.CurrencyCode;
            }

            li.ExtendedData[Core.Constants.ExtendedDataKeys.DraftOrderId] = draft.Id.ToString();
            li.ExtendedData[Core.Constants.ExtendedDataKeys.DraftOrderNumber] = draft.DraftNumber;
            madeLines[item.Id] = li;
            basket.LineItems.Add(li);
        }

        DraftAddons.Link(draft, madeLines);
        if (draft.DiscountAmount > 0m)
        {
            basket.LineItems.Add(lineItemFactory.CreateDiscountLineItem(
                draft.DiscountDescription ?? "Quote Discount",
                QuotedBasket.GetDiscountSku(draft.DraftNumber),
                -ToStoreAmount(draft.DiscountAmount)));
        }

        if (existingBasket != null)
        {
            basket.CustomerNote = existingBasket.CustomerNote;
            basket.DeliveryInstructions = existingBasket.DeliveryInstructions;
            basket.IsGift = existingBasket.IsGift;
            basket.GiftMessage = existingBasket.GiftMessage;
        }

        await CalculateAndSaveAsync(basket, ct);
        await OpenBasketAsync(basket, draft, addresses.IsSameAsBilling, ct);
        if (entered != null)
        {
            await KeepEnteredAsync(entered, basket, ct);
        }

        return Ok(new { success = true, basketId = basket.Id, redirectUrl });
    }

    [HttpGet("checkout/draft/{token}")]
    [HttpGet("{storePrefix}/checkout/draft/{token}")]
    [HttpGet("{storePrefix1}/{storePrefix2}/checkout/draft/{token}")]
    [ApiExplorerSettings(IgnoreApi = true)]
    [TypeFilter(typeof(LinkStatusPageFilter), Arguments = [false])]
    public async Task<IActionResult> HostedDraftLanding(string token, CancellationToken ct = default)
    {
        ApplySensitiveTokenHeaders();

        if (!settings.Value.EnableCheckout || !MatchesActiveStorePrefix())
        {
            return NotFound();
        }

        if (!TryAcquireRateLimit("landing"))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "Too many requests. Please try again shortly." });
        }

        // Keep HTTP GET strictly read-only so email link-scanners and prefetchers cannot mutate basket state or cookies.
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

        var earlierPayment = await GetEarlierPaymentAsync(draft, ct);
        if (earlierPayment.IsPaid)
        {
            return StatusCode(StatusCodes.Status410Gone, new { error = "This payment link is no longer active." });
        }

        var encodedDraftNumber = HtmlEncoder.Default.Encode(draft.DraftNumber);
        if (earlierPayment.Hold is { CanPayAnotherWay: false } hold)
        {
            return RenderLandingPage($"""
                    <h1>Order {encodedDraftNumber}</h1>
                    <p role="status">{HtmlEncoder.Default.Encode(hold.Message)}</p>
                """, StatusCodes.Status410Gone);
        }

        var postAction = StoreRoutingHelper.BuildCheckoutUrl(HttpContext, $"draft/{Uri.EscapeDataString(token)}");
        var encodedAction = HtmlEncoder.Default.Encode(postAction);
        var encodedTotal = HtmlEncoder.Default.Encode(currencyService.FormatWithSymbol(draft.Total, draft.CurrencySymbol));

        var antiforgeryInput = string.Empty;
        var antiforgery = HttpContext?.RequestServices?.GetService(typeof(IAntiforgery)) as IAntiforgery;
        if (antiforgery != null && HttpContext != null)
        {
            var tokens = antiforgery.GetAndStoreTokens(HttpContext);
            if (!string.IsNullOrWhiteSpace(tokens.RequestToken))
            {
                antiforgeryInput =
                    $"<input type=\"hidden\" name=\"{HtmlEncoder.Default.Encode(tokens.FormFieldName)}\" value=\"{HtmlEncoder.Default.Encode(tokens.RequestToken)}\" />";
            }
        }

        return RenderLandingPage($$"""
                    <h1>Order {{encodedDraftNumber}}</h1>
                    <p>Total due: {{encodedTotal}}</p>
                    <form id="merchello-draft-continue-form" method="post" action="{{encodedAction}}">
                        {{antiforgeryInput}}
                        <button type="submit">Continue to Checkout</button>
                    </form>
            """);
    }

    [HttpPost("checkout/draft/{token}")]
    [HttpPost("{storePrefix}/checkout/draft/{token}")]
    [HttpPost("{storePrefix1}/{storePrefix2}/checkout/draft/{token}")]
    [ApiExplorerSettings(IgnoreApi = true)]
    [TypeFilter(typeof(LinkStatusPageFilter), Arguments = [false])]
    public async Task<IActionResult> HostedDraftLandingPost(string token, CancellationToken ct = default)
    {
        ApplySensitiveTokenHeaders();

        if (!settings.Value.EnableCheckout || !MatchesActiveStorePrefix())
        {
            return NotFound();
        }

        var antiforgery = HttpContext?.RequestServices?.GetService(typeof(IAntiforgery)) as IAntiforgery;
        if (antiforgery != null && HttpContext != null)
        {
            try
            {
                await antiforgery.ValidateRequestAsync(HttpContext);
            }
            catch (AntiforgeryValidationException)
            {
                return BadRequest(new { error = "Invalid or missing security token. Please reopen your payment link." });
            }
        }

        var startResult = await StartDraftCheckout(token, ct);
        if (startResult is OkObjectResult ok && ok.Value != null)
        {
            var redirectProp = ok.Value.GetType().GetProperty("redirectUrl")?.GetValue(ok.Value)?.ToString();
            return LocalRedirect(ResolveSafeLocalRedirect(redirectProp));
        }

        // A person reads this answer, so it is a page
        return startResult is ObjectResult { StatusCode: StatusCodes.Status410Gone } gone &&
               gone.Value?.GetType().GetProperty("error")?.GetValue(gone.Value) is string error
            ? RenderLandingPage($"<p role=\"status\">{HtmlEncoder.Default.Encode(error)}</p>", StatusCodes.Status410Gone)
            : startResult;
    }

    private void ApplySensitiveTokenHeaders()
    {
        if (Response == null)
        {
            return;
        }

        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
        Response.Headers["Pragma"] = "no-cache";
        Response.Headers["Expires"] = "0";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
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

    private ContentResult RenderLandingPage(string content, int statusCode = StatusCodes.Status200OK)
    {
        var html = $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
                <meta charset="utf-8" />
                <meta name="viewport" content="width=device-width, initial-scale=1.0" />
                <meta name="robots" content="noindex, nofollow" />
                <meta name="referrer" content="no-referrer" />
                <title>Continue to Checkout</title>
                <style>
                    body { font-family: system-ui, -apple-system, sans-serif; display: flex; min-height: 100vh; align-items: center; justify-content: center; margin: 0; background: #f8fafc; color: #0f172a; }
                    main { background: #ffffff; border: 1px solid #e2e8f0; border-radius: 12px; padding: 32px; max-width: 420px; width: 100%; text-align: center; }
                    button { background: #0f172a; color: #ffffff; border: 0; border-radius: 8px; padding: 12px 20px; font-size: 15px; font-weight: 600; cursor: pointer; }
                    p { color: #475569; margin: 0 0 20px; }
                </style>
            </head>
            <body>
                <main>
                    {{content}}
                </main>
                <script>
                    (function () {
                        var form = document.getElementById("merchello-draft-continue-form");
                        if (!form) {
                            return;
                        }
                        try {
                            if (window.history && typeof window.history.replaceState === "function") {
                                var cleaned = window.location.pathname.replace(/\/draft\/[^/]+\/?$/i, "/draft");
                                if (cleaned !== window.location.pathname || window.location.search) {
                                    window.history.replaceState(null, "", cleaned);
                                }
                            }
                        } catch (_) {}
                        form.submit();
                    })();
                </script>
            </body>
            </html>
            """;

        return new ContentResult { Content = html, ContentType = "text/html; charset=utf-8", StatusCode = statusCode };
    }

    /// <summary>
    /// What happened to a payment that was made for this draft order before, from this browser or another one.
    /// </summary>
    private async Task<EarlierPayment> GetEarlierPaymentAsync(DraftOrder draft, CancellationToken ct)
    {
        var invoice = draft.ConvertedInvoiceId.HasValue && invoiceService != null
            ? await invoiceService.GetInvoiceAsync(draft.ConvertedInvoiceId.Value, ct)
            : null;
        var state = draftOrderService.GetConvertedInvoicePaymentState(invoice);
        var hold = invoice?.BasketId is { } basketId && invoiceService is ICheckoutInvoiceService checkoutInvoices
            ? await checkoutInvoices.GetPaymentHoldAsync(basketId, ct)
            : null;
        if (hold == null && state == DraftOrderCheckoutPaymentState.PaymentInProgress)
        {
            hold = new PaymentHold(PaymentInProgressError, "checkout.paymentInFlight", CanPayAnotherWay: false);
        }

        return new EarlierPayment(state == DraftOrderCheckoutPaymentState.Paid, hold, invoice?.BasketId);
    }

    /// <summary>
    /// Whether this browser checked out with this basket. The basket itself can be gone.
    /// </summary>
    private async Task<bool> IsBasketOfThisBrowserAsync(Guid basketId, Basket? currentBasket, CancellationToken ct)
    {
        var cookie = Request.Cookies[StorefrontCookieHelper.ResolveCookieName(Core.Constants.Cookies.BasketId, storeContext)];
        return currentBasket?.Id == basketId ||
               (Guid.TryParse(cookie, out var cookieBasketId) && cookieBasketId == basketId) ||
               QuoteBuyer.IsIn(await checkoutSessionService.GetSessionAsync(basketId, ct));
    }

    private ObjectResult PaymentHeld(PaymentHold hold) =>
        StatusCode(StatusCodes.Status410Gone, new { error = hold.Message, errorKey = hold.MessageKey });

    private async Task CalculateAndSaveAsync(Basket basket, CancellationToken ct)
    {
        await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = basket.ShippingAddress.CountryCode,
            RegionCode = basket.ShippingAddress.CountyState?.RegionCode,
            ShippingAmountOverride = QuotedBasket.GetShippingAmount(basket)
        }, ct);
        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket }, ct);
    }

    /// <summary>
    /// Puts this browser on the basket of the quote, in the quote's currency and delivery country.
    /// </summary>
    private async Task OpenBasketAsync(Basket basket, DraftOrder draft, bool isSameAsBilling, CancellationToken ct)
    {
        await checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = basket.Id,
            Billing = basket.BillingAddress,
            Shipping = basket.ShippingAddress,
            SameAsBilling = isSameAsBilling,
            PreserveExistingMarketingPreference = true
        }, ct);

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
    }

    /// <summary>
    /// Takes what the buyer entered besides the addresses to the basket that is made again after staff changed the draft
    /// order. A delivery choice only stays for the same destination, and checkout checks it against the new quote.
    /// </summary>
    private async Task KeepEnteredAsync(CheckoutSession entered, Basket basket, CancellationToken ct)
    {
        if (entered.HasExplicitMarketingPreference == true)
        {
            await checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
            {
                BasketId = basket.Id,
                Billing = basket.BillingAddress,
                Shipping = basket.ShippingAddress,
                SameAsBilling = (await checkoutSessionService.GetSessionAsync(basket.Id, ct)).ShippingSameAsBilling,
                AcceptsMarketing = entered.AcceptsMarketing,
                MarketingConsentSource = entered.MarketingConsentSource
            }, ct);
        }

        if (entered.SelectedShippingOptions.Count > 0 && QuoteBuyer.AreSame(entered.ShippingAddress, basket.ShippingAddress))
        {
            await checkoutSessionService.SaveShippingSelectionsAsync(new SaveSessionShippingSelectionsParameters
            {
                BasketId = basket.Id,
                Selections = entered.SelectedShippingOptions,
                DeliveryDates = entered.SelectedDeliveryDates
            }, ct);
        }

        await checkoutSessionService.SaveSelectedPaymentMethodAsync(
            basket.Id, entered.SelectedPaymentProviderAlias, entered.SelectedPaymentMethodAlias, ct);
        await checkoutSessionService.SaveOrderNotesAsync(
            basket.Id, entered.CustomerNote, entered.DeliveryInstructions, entered.IsGift, entered.GiftMessage, ct);
        if (entered.AppliedGiftCards.Count > 0)
        {
            await checkoutSessionService.SaveAppliedGiftCardsAsync(basket.Id, entered.AppliedGiftCards, ct);
        }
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

    /// <param name="IsPaid">Whether the store has the money.</param>
    /// <param name="Hold">Why the draft order must not be charged again yet, or null.</param>
    /// <param name="BasketId">The basket the payment was made from.</param>
    private sealed record EarlierPayment(bool IsPaid, PaymentHold? Hold, Guid? BasketId);
}
