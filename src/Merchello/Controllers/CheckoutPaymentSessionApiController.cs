using Merchello.Core.Payments.Dtos;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Filters;
using Merchello.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Api.Common.Attributes;

namespace Merchello.Controllers;

/// <summary>
/// Public API controller for checking a live checkout payment session before it is charged.
/// </summary>
[ApiController]
[Route("api/merchello/checkout/payment-session")]
[ApiExplorerSettings(GroupName = Core.Constants.StorefrontApiName)]
[MapToApi(Core.Constants.StorefrontApiName)]
[AllowAnonymous]
[ServiceFilter(typeof(CheckoutExceptionFilter))]
[AgentCheckoutContext]
public class CheckoutPaymentSessionApiController(
    ICheckoutPaymentsOrchestrationService checkoutPaymentsOrchestrationService,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IRateLimiter? rateLimiter = null,
    ICorsPolicyProvider? corsPolicyProvider = null,
    IAgentCheckoutPaymentStarter? agentCheckoutPaymentStarter = null) : ControllerBase
{
    private const int MaxRequestsPerMinute = 30;

    /// <summary>
    /// Checks that a payment session still matches the basket. Call it right before confirming a payment in the
    /// browser, and only confirm when <c>isCurrent</c> is true.
    /// </summary>
    [HttpPost("check")]
    [ProducesResponseType<CheckPaymentSessionResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<CheckPaymentSessionResultDto>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> CheckPaymentSession(
        [FromBody] CheckPaymentSessionDto request,
        CancellationToken cancellationToken = default)
    {
        if (await StorefrontCsrfValidator.ValidateAsync(HttpContext, storeSettingsService, corsPolicyProvider, cancellationToken) is { } csrfError)
        {
            return csrfError;
        }

        if (RefuseTooMany("payment-session-check") is { } tooMany)
        {
            return tooMany;
        }

        // A site that replaced the payment service has no check to run, so its checkout keeps working as before
        return Ok(checkoutPaymentsOrchestrationService is ICheckoutPaymentSessionCheckService checkService
            ? await checkService.CheckPaymentSessionAsync(request, cancellationToken)
            : new CheckPaymentSessionResultDto { IsCurrent = true });
    }

    /// <summary>
    /// Call it when the buyer of an agent's checkout (<c>isAgentCheckout</c>) presses Pay for the first time, before anything
    /// is saved or a payment session is opened. Until then the page only shows that checkout. When
    /// <c>isTotalChanged</c> is true, show the new total and let the buyer press Pay again.
    /// </summary>
    [HttpPost("start")]
    [ProducesResponseType<StartCheckoutPaymentResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<CheckPaymentSessionResultDto>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> StartPayment(CancellationToken cancellationToken = default)
    {
        if (await StorefrontCsrfValidator.ValidateAsync(HttpContext, storeSettingsService, corsPolicyProvider, cancellationToken) is { } csrfError)
        {
            return csrfError;
        }

        if (RefuseTooMany("payment-start") is { } tooMany)
        {
            return tooMany;
        }

        return Ok(agentCheckoutPaymentStarter == null
            ? new StartCheckoutPaymentResultDto { Success = true }
            : await agentCheckoutPaymentStarter.StartAsync(cancellationToken));
    }

    /// <summary>
    /// Tells whether an earlier payment stops the current basket from being paid. Ask when a payment is refused.
    /// </summary>
    /// <param name="invoiceId">The invoice, when it is paid with <c>POST /{invoiceId}/pay</c> instead of from the basket.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("hold")]
    [ProducesResponseType<PaymentHoldDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPaymentHold(
        [FromQuery] Guid? invoiceId = null,
        CancellationToken cancellationToken = default) =>
        Ok(checkoutPaymentsOrchestrationService is ICheckoutPaymentSessionCheckService checkService
            ? await checkService.GetPaymentHoldAsync(invoiceId, cancellationToken)
            : new PaymentHoldDto());

    /// <summary>
    /// Lets the shopper pay another way after an earlier payment was never confirmed. Call it only when
    /// <c>canPayAnotherWay</c> is true and the shopper accepted that both payments could go through.
    /// </summary>
    /// <param name="invoiceId">The invoice, when it is paid with <c>POST /{invoiceId}/pay</c> instead of from the basket.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpPost("hold/release")]
    [ProducesResponseType<PaymentHoldDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<CheckPaymentSessionResultDto>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> ReleasePaymentHold(
        [FromQuery] Guid? invoiceId = null,
        CancellationToken cancellationToken = default)
    {
        if (await StorefrontCsrfValidator.ValidateAsync(HttpContext, storeSettingsService, corsPolicyProvider, cancellationToken) is { } csrfError)
        {
            return csrfError;
        }

        if (RefuseTooMany("payment-hold-release") is { } tooMany)
        {
            return tooMany;
        }

        return Ok(checkoutPaymentsOrchestrationService is ICheckoutPaymentSessionCheckService checkService
            ? await checkService.ReleasePaymentHoldAsync(invoiceId, cancellationToken)
            : new PaymentHoldDto());
    }

    /// <summary>
    /// Refuses too many requests from one address.
    /// </summary>
    private IActionResult? RefuseTooMany(string action)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return rateLimiter?.TryAcquire($"checkout-pay:{action}:{ip}", MaxRequestsPerMinute, TimeSpan.FromMinutes(1)).IsAllowed == false
            ? StatusCode(StatusCodes.Status429TooManyRequests, new CheckPaymentSessionResultDto
            {
                ErrorMessage = "Too many payment attempts. Please wait a moment and try again.",
                ErrorMessageKey = "checkout.tooManyPaymentAttempts"
            })
            : null;
    }
}
