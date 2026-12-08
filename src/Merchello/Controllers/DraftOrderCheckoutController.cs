using Merchello.Core.Accounting.Factories;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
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
    IOptions<MerchelloSettings> settings) : ControllerBase
{
    [HttpGet("api/merchello/checkout/draft/{token}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status410Gone)]
    public async Task<IActionResult> GetDraftPreview(string token, CancellationToken ct = default)
    {
        var draft = await draftOrderService.GetByTokenAsync(token, ct);
        if (draft == null)
        {
            return NotFound(new { error = "Payment link not found." });
        }

        if (draft.Status == DraftOrderStatus.Completed)
        {
            return StatusCode(StatusCodes.Status410Gone, new { error = "This draft order has already been paid.", invoiceId = draft.ConvertedInvoiceId });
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
            landingUrl = draft.PaymentLinkLandingUrl,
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
    public async Task<IActionResult> StartDraftCheckout(string token, CancellationToken ct = default)
    {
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

        var basket = checkoutService.CreateBasket(draft.CurrencyCode, draft.CurrencySymbol, draft.CustomerId);
        basket.BillingAddress = draft.BillingAddress;
        basket.ShippingAddress = draft.ShippingSameAsBilling ? draft.BillingAddress : draft.ShippingAddress;

        foreach (var item in draft.LineItems.OrderBy(li => li.SortOrder))
        {
            var li = LineItemFactory.CreateCustomLineItem(
                Guid.Empty,
                item.Name,
                item.Sku ?? $"DRAFT-{item.SortOrder + 1}",
                item.UnitPrice,
                item.Cost,
                item.Quantity,
                item.IsTaxable && !draft.TaxExempt,
                draft.TaxExempt ? 0m : item.TaxRate);
            li.ProductId = item.ProductId;
            li.LineItemType = item.LineItemType;
            li.ExtendedData[Core.Constants.ExtendedDataKeys.DraftOrderId] = draft.Id.ToString();
            li.ExtendedData[Core.Constants.ExtendedDataKeys.DraftOrderNumber] = draft.DraftNumber;
            basket.LineItems.Add(li);
        }

        if (draft.DiscountAmount > 0m)
        {
            basket.LineItems.Add(lineItemFactory.CreateDiscountLineItem(
                draft.DiscountDescription ?? "Quote Discount",
                $"DRAFT-DISC-{draft.DraftNumber}",
                -draft.DiscountAmount));
        }

        await checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = basket.ShippingAddress.CountryCode,
            RegionCode = basket.ShippingAddress.CountyState?.RegionCode,
            ShippingAmountOverride = draft.ShippingAmount
        }, ct);

        await checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket }, ct);
        await checkoutSessionService.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = basket.Id,
            Billing = basket.BillingAddress,
            Shipping = basket.ShippingAddress,
            SameAsBilling = draft.ShippingSameAsBilling
        }, ct);

        Response.Cookies.Append(
            Core.Constants.Cookies.BasketId,
            basket.Id.ToString(),
            StorefrontCookieHelper.BuildAppendOptions(
                settings.Value.Cookies,
                HttpContext,
                expires: DateTimeOffset.UtcNow.AddDays(7),
                httpOnly: true));

        var redirectUrl = !string.IsNullOrWhiteSpace(draft.PaymentLinkLandingUrl) &&
                          Uri.IsWellFormedUriString(draft.PaymentLinkLandingUrl, UriKind.Relative)
            ? draft.PaymentLinkLandingUrl
            : "/checkout";

        return Ok(new { success = true, basketId = basket.Id, redirectUrl });
    }

    [HttpGet("checkout/draft/{token}")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> HostedDraftLanding(string token, CancellationToken ct = default)
    {
        if (!settings.Value.EnableCheckout)
        {
            return NotFound();
        }

        var startResult = await StartDraftCheckout(token, ct);
        if (startResult is OkObjectResult ok && ok.Value != null)
        {
            var redirectProp = ok.Value.GetType().GetProperty("redirectUrl")?.GetValue(ok.Value)?.ToString();
            return Redirect(string.IsNullOrWhiteSpace(redirectUrlOrDefault(redirectProp)) ? "/checkout" : redirectProp!);
        }

        return startResult;
    }

    private static string redirectUrlOrDefault(string? url) => string.IsNullOrWhiteSpace(url) ? "/checkout" : url;
}
