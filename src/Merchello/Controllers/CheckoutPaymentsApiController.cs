using System.Text.Encodings.Web;
using System.Text.Json;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Filters;
using Merchello.Routing;
using Merchello.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Api.Common.Attributes;

namespace Merchello.Controllers;

/// <summary>
/// Public API controller for checkout payment operations.
/// </summary>
[ApiController]
[Route("api/merchello/checkout")]
[ApiExplorerSettings(GroupName = Core.Constants.StorefrontApiName)]
[MapToApi(Core.Constants.StorefrontApiName)]
[AllowAnonymous]
[ServiceFilter(typeof(CheckoutExceptionFilter))]
[AgentCheckoutContext]
[RecordPaymentArrival]
public class CheckoutPaymentsApiController(
    ICheckoutPaymentsOrchestrationService checkoutPaymentsOrchestrationService,
    IOptions<MerchelloSettings>? merchelloSettings = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IRateLimiter? rateLimiter = null,
    ICorsPolicyProvider? corsPolicyProvider = null,
    IAgentCheckoutPaymentStarter? agentCheckoutPaymentStarter = null) : ControllerBase
{
    private const int MaxPaymentRequestsPerMinute = 30;
    private static readonly TimeSpan PaymentRateLimitWindow = TimeSpan.FromMinutes(1);
    private static readonly JsonSerializerOptions HtmlSafeJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.Default
    };
    [HttpGet("payment-methods")]
    [ProducesResponseType<IReadOnlyCollection<PaymentMethodDto>>(StatusCodes.Status200OK)]
    public Task<IReadOnlyCollection<PaymentMethodDto>> GetPaymentMethods(CancellationToken cancellationToken = default) =>
        checkoutPaymentsOrchestrationService.GetPaymentMethodsAsync(cancellationToken);

    [HttpPost("{invoiceId:guid}/pay")]
    [ProducesResponseType<PaymentSessionResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CreatePaymentSession(
        Guid invoiceId,
        [FromBody] InitiatePaymentDto request,
        CancellationToken cancellationToken = default)
    {
        if (!TryAcquirePaymentRateLimit("pay-invoice"))
        {
            return TooManyPaymentRequests();
        }

        return ToActionResult(await checkoutPaymentsOrchestrationService.CreatePaymentSessionAsync(
            invoiceId,
            request,
            cancellationToken));
    }

    [HttpGet("return")]
    [ProducesResponseType<PaymentReturnResultDto>(StatusCodes.Status200OK)]
    public async Task<PaymentReturnResultDto> HandleReturn(
        [FromQuery] PaymentReturnQueryDto query,
        CancellationToken cancellationToken = default)
    {
        var result = await checkoutPaymentsOrchestrationService.HandleReturnAsync(query, cancellationToken);
        result.RedirectUrl = StoreRoutingHelper.ApplyStorePrefixToCheckoutPath(HttpContext, result.RedirectUrl);
        return result;
    }

    [HttpGet("cancel")]
    [ProducesResponseType<PaymentReturnResultDto>(StatusCodes.Status200OK)]
    public async Task<PaymentReturnResultDto> HandleCancel(
        [FromQuery] PaymentReturnQueryDto query,
        CancellationToken cancellationToken = default)
    {
        var result = await checkoutPaymentsOrchestrationService.HandleCancelAsync(query, cancellationToken);
        result.RedirectUrl = StoreRoutingHelper.ApplyStorePrefixToCheckoutPath(HttpContext, result.RedirectUrl);
        return result;
    }

    [HttpPost("pay")]
    [ProducesResponseType<PaymentSessionResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> InitiatePayment(
        [FromBody] InitiatePaymentDto request,
        CancellationToken cancellationToken = default)
    {
        if (!TryAcquirePaymentRateLimit("pay"))
        {
            return TooManyPaymentRequests();
        }

        return ToActionResult(await checkoutPaymentsOrchestrationService.InitiatePaymentAsync(request, cancellationToken));
    }

    [HttpPost("process-payment")]
    [ProducesResponseType<ProcessPaymentResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ProcessPayment(
        [FromBody] ProcessPaymentDto request,
        CancellationToken cancellationToken = default)
    {
        if (!TryAcquirePaymentRateLimit("process-payment"))
        {
            return TooManyPaymentRequests();
        }

        return ToActionResult(await checkoutPaymentsOrchestrationService.ProcessPaymentAsync(request, cancellationToken));
    }

    [HttpPost("process-direct-payment")]
    [ProducesResponseType<ProcessPaymentResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ProcessDirectPayment(
        [FromBody] ProcessDirectPaymentDto request,
        CancellationToken cancellationToken = default)
    {
        if (!TryAcquirePaymentRateLimit("process-direct"))
        {
            return TooManyPaymentRequests();
        }

        if (await RefuseAgentCheckoutAsync(cancellationToken) is { } refusal)
        {
            return refusal;
        }

        return ToActionResult(await checkoutPaymentsOrchestrationService.ProcessDirectPaymentAsync(request, cancellationToken));
    }

    [HttpGet("express-methods")]
    [ProducesResponseType<IReadOnlyCollection<ExpressCheckoutMethodDto>>(StatusCodes.Status200OK)]
    public Task<IReadOnlyCollection<ExpressCheckoutMethodDto>> GetExpressCheckoutMethods(
        CancellationToken cancellationToken = default) =>
        checkoutPaymentsOrchestrationService.GetExpressCheckoutMethodsAsync(cancellationToken);

    [HttpPost("express")]
    [ProducesResponseType<ExpressCheckoutResponseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ProcessExpressCheckout(
        [FromBody] ExpressCheckoutRequestDto request,
        CancellationToken cancellationToken = default)
    {
        if (!TryAcquirePaymentRateLimit("express"))
        {
            return TooManyPaymentRequests();
        }

        return ToActionResult(await checkoutPaymentsOrchestrationService.ProcessExpressCheckoutAsync(
            request,
            cancellationToken));
    }

    [HttpGet("express-config")]
    [ProducesResponseType<ExpressCheckoutConfigDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> GetExpressCheckoutConfig(
        CancellationToken cancellationToken = default)
    {
        if (!TryAcquirePaymentRateLimit("express-config"))
        {
            return TooManyPaymentRequests();
        }

        return Ok(await checkoutPaymentsOrchestrationService.GetExpressCheckoutConfigAsync(cancellationToken));
    }

    [HttpPost("express/quote")]
    [ProducesResponseType<ExpressQuoteResponseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> QuoteExpressCheckout(
        [FromBody] ExpressQuoteRequestDto request,
        CancellationToken cancellationToken = default)
    {
        if (!TryAcquirePaymentRateLimit("express-quote"))
        {
            return TooManyPaymentRequests();
        }

        return ToActionResult(await checkoutPaymentsOrchestrationService.QuoteExpressCheckoutAsync(
            request,
            cancellationToken));
    }

    [HttpPost("express-payment-intent")]
    [ProducesResponseType<ExpressPaymentIntentResponseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateExpressPaymentIntent(
        [FromBody] ExpressPaymentIntentRequestDto request,
        CancellationToken cancellationToken = default)
    {
        if (!TryAcquirePaymentRateLimit("express-intent"))
        {
            return TooManyPaymentRequests();
        }

        if (await RefuseAgentCheckoutAsync(cancellationToken) is { } refusal)
        {
            return refusal;
        }

        return ToActionResult(await checkoutPaymentsOrchestrationService.CreateExpressPaymentIntentAsync(
            request,
            cancellationToken));
    }

    [HttpPost("{providerAlias}/create-order")]
    [ProducesResponseType<CreateWidgetOrderResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateWidgetOrder(
        string providerAlias,
        [FromBody] CreateWidgetOrderDto request,
        CancellationToken cancellationToken = default)
    {
        if (!TryAcquirePaymentRateLimit("widget-create"))
        {
            return TooManyPaymentRequests();
        }

        if (await RefuseAgentCheckoutAsync(cancellationToken) is { } refusal)
        {
            return refusal;
        }

        return ToActionResult(await checkoutPaymentsOrchestrationService.CreateWidgetOrderAsync(
            providerAlias,
            request,
            cancellationToken));
    }

    [HttpPost("{providerAlias}/capture-order")]
    [ProducesResponseType<CaptureWidgetOrderResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CaptureWidgetOrder(
        string providerAlias,
        [FromBody] CaptureWidgetOrderDto request,
        CancellationToken cancellationToken = default)
    {
        if (!TryAcquirePaymentRateLimit("widget-capture"))
        {
            return TooManyPaymentRequests();
        }

        return ToActionResult(await checkoutPaymentsOrchestrationService.CaptureWidgetOrderAsync(
            providerAlias,
            request,
            cancellationToken));
    }

    [HttpPost("worldpay/apple-pay-validate")]
    [ProducesResponseType<object>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> ValidateWorldPayApplePayMerchant(
        [FromBody] ApplePayValidationRequestDto request,
        CancellationToken cancellationToken = default)
    {
        if (!TryAcquirePaymentRateLimit("apple-pay-validate"))
        {
            return TooManyPaymentRequests();
        }

        return ToActionResult(await checkoutPaymentsOrchestrationService.ValidateWorldPayApplePayMerchantAsync(
            request,
            cancellationToken));
    }

    [HttpPost("paypal/patch-order")]
    [ProducesResponseType<ExpressQuoteResponseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> PatchPayPalExpressOrder(
        [FromBody] PatchPayPalExpressOrderDto request,
        CancellationToken cancellationToken = default)
    {
        if (!TryAcquirePaymentRateLimit("paypal-patch"))
        {
            return TooManyPaymentRequests();
        }

        return ToActionResult(await checkoutPaymentsOrchestrationService.PatchPayPalExpressOrderAsync(
            request,
            cancellationToken));
    }

    /// <summary>
    /// WorldPay 3D Secure ACS challenge iframe return endpoint.
    /// Notifies the parent checkout window via postMessage to same-origin (and configured Store.WebsiteUrl origin for headless SPAs)
    /// when the issuer challenge completes.
    /// </summary>
    [HttpPost("worldpay/3ds-return")]
    [HttpGet("worldpay/3ds-return")]
    [ApiExplorerSettings(IgnoreApi = true)]
    [Produces("text/html")]
    public async Task<IActionResult> WorldPayThreeDsReturn(CancellationToken cancellationToken = default)
    {
        var configuredOriginJson = await ResolveConfiguredStoreOriginJsonAsync(cancellationToken);

        var html = $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head><meta charset="utf-8" /><title>Verification Complete</title></head>
            <body>
            <script>
            (function () {
              try {
                if (window.parent && window.parent !== window) {
                  var targets = [window.location.origin];
                  var configuredOrigin = {{configuredOriginJson}};
                  if (configuredOrigin && targets.indexOf(configuredOrigin) === -1) {
                    targets.push(configuredOrigin);
                  }
                  for (var i = 0; i < targets.length; i++) {
                    window.parent.postMessage({ type: "3ds-challenge-complete" }, targets[i]);
                  }
                }
              } catch (_) {}
            })();
            </script>
            </body>
            </html>
            """;

        return Content(html, "text/html; charset=utf-8");
    }

    /// <summary>
    /// Opayo 3D Secure v2 ACS challenge iframe return endpoint (notificationURL).
    /// Receives the ACS POSTed cRes/cres value and forwards it via postMessage to the parent checkout window
    /// (same-origin and configured Store.WebsiteUrl origin for headless SPAs).
    /// </summary>
    [HttpPost("opayo/3ds-return")]
    [HttpGet("opayo/3ds-return")]
    [AllowAnonymous]
    [ApiExplorerSettings(IgnoreApi = true)]
    [Produces("text/html")]
    public async Task<IActionResult> OpayoThreeDsReturn(CancellationToken cancellationToken = default)
    {
        string? cRes = null;
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(cancellationToken);
            cRes = form["cres"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(cRes))
            {
                cRes = form["cRes"].FirstOrDefault();
            }
        }

        if (string.IsNullOrWhiteSpace(cRes))
        {
            cRes = Request.Query["cres"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(cRes))
            {
                cRes = Request.Query["cRes"].FirstOrDefault();
            }
        }

        var trimmedCRes = string.IsNullOrWhiteSpace(cRes) ? null : cRes.Trim();
        var cResJson = JsonSerializer.Serialize(trimmedCRes, HtmlSafeJsonOptions);
        var configuredOriginJson = await ResolveConfiguredStoreOriginJsonAsync(cancellationToken);

        var html = $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head><meta charset="utf-8" /><title>Verification Complete</title></head>
            <body>
            <script>
            (function () {
              try {
                if (window.parent && window.parent !== window) {
                  var targets = [window.location.origin];
                  var configuredOrigin = {{configuredOriginJson}};
                  if (configuredOrigin && targets.indexOf(configuredOrigin) === -1) {
                    targets.push(configuredOrigin);
                  }
                  var payload = { type: "opayo-3ds-challenge-complete", cRes: {{cResJson}} };
                  for (var i = 0; i < targets.length; i++) {
                    window.parent.postMessage(payload, targets[i]);
                  }
                }
              } catch (_) {}
            })();
            </script>
            </body>
            </html>
            """;

        return Content(html, "text/html; charset=utf-8");
    }

    private async Task<string> ResolveConfiguredStoreOriginJsonAsync(CancellationToken cancellationToken)
    {
        var websiteUrl = merchelloSettings?.Value.Store.WebsiteUrl;
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.Store.WebsiteUrl))
            {
                websiteUrl = runtime.Merchello.Store.WebsiteUrl;
            }
        }

        string? configuredOrigin = null;
        if (!string.IsNullOrWhiteSpace(websiteUrl) &&
            Uri.TryCreate(websiteUrl.Trim(), UriKind.Absolute, out var uri) &&
            (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            configuredOrigin = uri.GetLeftPart(UriPartial.Authority);
        }

        return configuredOrigin != null
            ? JsonSerializer.Serialize(configuredOrigin, HtmlSafeJsonOptions)
            : "null";
    }

    [HttpGet("payment-options")]
    [ProducesResponseType<CheckoutPaymentOptionsDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPaymentOptions(CancellationToken cancellationToken = default) =>
        ToActionResult(await checkoutPaymentsOrchestrationService.GetPaymentOptionsAsync(cancellationToken));

    [HttpPost("process-saved-payment")]
    [ProducesResponseType<ProcessPaymentResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ProcessSavedPayment(
        [FromBody] ProcessSavedPaymentMethodDto request,
        CancellationToken cancellationToken = default)
    {
        if (await StorefrontCsrfValidator.ValidateAsync(HttpContext, storeSettingsService, corsPolicyProvider, cancellationToken) is { } csrfError)
        {
            return csrfError;
        }

        if (!TryAcquirePaymentRateLimit("saved-pay"))
        {
            return TooManyPaymentRequests();
        }

        if (await RefuseAgentCheckoutAsync(cancellationToken) is { } refusal)
        {
            return refusal;
        }

        return ToActionResult(await checkoutPaymentsOrchestrationService.ProcessSavedPaymentAsync(
            request,
            cancellationToken));
    }

    [HttpPost("complete-free-order")]
    [ProducesResponseType<ProcessPaymentResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CompleteFreeOrder(
        [FromBody] CompleteZeroTotalCheckoutDto? request = null,
        CancellationToken cancellationToken = default)
    {
        if (await StorefrontCsrfValidator.ValidateAsync(HttpContext, storeSettingsService, corsPolicyProvider, cancellationToken) is { } csrfError)
        {
            return csrfError;
        }

        if (!TryAcquirePaymentRateLimit("free-order"))
        {
            return TooManyPaymentRequests();
        }

        if (await RefuseAgentCheckoutAsync(cancellationToken) is { } refusal)
        {
            return refusal;
        }

        return ToActionResult(await checkoutPaymentsOrchestrationService.CompleteZeroTotalCheckoutAsync(
            request,
            cancellationToken));
    }

    [HttpPost("payment-method")]
    [ProducesResponseType<CheckoutBasketDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> SelectPaymentMethod(
        [FromBody] SelectPaymentMethodDto request,
        CancellationToken cancellationToken = default)
    {
        if (!TryAcquirePaymentRateLimit("payment-method"))
        {
            return TooManyPaymentRequests();
        }

        return ToActionResult(await checkoutPaymentsOrchestrationService.SelectPaymentMethodAsync(
            request,
            cancellationToken));
    }

    /// <summary>
    /// Changes the "save payment method" choice on the current payment session without creating a new one.
    /// </summary>
    [HttpPost("payment-session/vault")]
    [ProducesResponseType<UpdatePaymentSessionVaultResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> UpdatePaymentSessionVault(
        [FromBody] UpdatePaymentSessionVaultDto request,
        CancellationToken cancellationToken = default)
    {
        if (await StorefrontCsrfValidator.ValidateAsync(HttpContext, storeSettingsService, corsPolicyProvider, cancellationToken) is { } csrfError)
        {
            return csrfError;
        }

        if (!TryAcquirePaymentRateLimit("payment-session-vault"))
        {
            return TooManyPaymentRequests();
        }

        return ToActionResult(await checkoutPaymentsOrchestrationService.UpdatePaymentSessionVaultAsync(
            request,
            cancellationToken));
    }

    private bool TryAcquirePaymentRateLimit(string bucket)
    {
        if (rateLimiter == null)
        {
            return true;
        }

        var ip = HttpContext?.Connection.RemoteIpAddress?.ToString();
        if (string.IsNullOrWhiteSpace(ip))
        {
            ip = "unknown";
        }

        var result = rateLimiter.TryAcquire($"checkout-pay:{bucket}:{ip}", MaxPaymentRequestsPerMinute, PaymentRateLimitWindow);
        return result.IsAllowed;
    }

    /// <summary>
    /// For every action that charges the current basket, after its other checks. When that is the checkout of an agent and
    /// somebody is signed in who is not its customer yet, they become it here, and see the total that is theirs before they
    /// pay it.
    /// </summary>
    private async Task<IActionResult?> RefuseAgentCheckoutAsync(CancellationToken cancellationToken) =>
        agentCheckoutPaymentStarter != null && await agentCheckoutPaymentStarter.RefuseAsync(cancellationToken) is { } refusal
            ? BadRequest(refusal)
            : null;

    private IActionResult TooManyPaymentRequests() =>
        StatusCode(StatusCodes.Status429TooManyRequests, new ProcessPaymentResultDto
        {
            Success = false,
            ErrorMessage = "Too many payment attempts. Please wait a moment and try again."
        });

    private IActionResult ToActionResult(CheckoutApiResult result)
    {
        ApplyStoreCheckoutPrefix(result.Payload);
        return StatusCode(result.StatusCode, result.Payload);
    }

    private void ApplyStoreCheckoutPrefix(object? payload)
    {
        switch (payload)
        {
            case ProcessPaymentResultDto p:
                p.RedirectUrl = StoreRoutingHelper.ApplyStorePrefixToCheckoutPath(HttpContext, p.RedirectUrl);
                break;
            case PaymentSessionResultDto s:
                s.RedirectUrl = StoreRoutingHelper.ApplyStorePrefixToCheckoutPath(HttpContext, s.RedirectUrl);
                break;
            case ExpressCheckoutResponseDto e:
                e.RedirectUrl = StoreRoutingHelper.ApplyStorePrefixToCheckoutPath(HttpContext, e.RedirectUrl);
                break;
            case CaptureWidgetOrderResultDto c:
                c.RedirectUrl = StoreRoutingHelper.ApplyStorePrefixToCheckoutPath(HttpContext, c.RedirectUrl);
                break;
            case PaymentReturnResultDto r:
                r.RedirectUrl = StoreRoutingHelper.ApplyStorePrefixToCheckoutPath(HttpContext, r.RedirectUrl);
                break;
        }
    }
}
