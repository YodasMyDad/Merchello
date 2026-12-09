using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Payments.Dtos;

namespace Merchello.Services;

/// <summary>
/// Orchestrates express checkout (Apple Pay, Google Pay, Stripe Payment Request, PayPal Express),
/// live non-mutating express wallet quotes, widget create/capture flows, and Apple Pay merchant validation.
/// </summary>
public interface ICheckoutExpressPaymentService
{
    Task<IReadOnlyCollection<ExpressCheckoutMethodDto>> GetExpressCheckoutMethodsAsync(
        CancellationToken cancellationToken = default);

    Task<CheckoutApiResult> ProcessExpressCheckoutAsync(
        ExpressCheckoutRequestDto request,
        CancellationToken cancellationToken = default);

    Task<ExpressCheckoutConfigDto> GetExpressCheckoutConfigAsync(
        CancellationToken cancellationToken = default);

    Task<ExpressCheckoutConfigDto> BuildExpressConfigFromBasketAsync(
        Basket basket,
        CancellationToken ct = default);

    Task<CheckoutApiResult> QuoteExpressCheckoutAsync(
        ExpressQuoteRequestDto request,
        CancellationToken cancellationToken = default);

    Task<CheckoutApiResult> CreateExpressPaymentIntentAsync(
        ExpressPaymentIntentRequestDto request,
        CancellationToken cancellationToken = default);

    Task<CheckoutApiResult> CreateWidgetOrderAsync(
        string providerAlias,
        CreateWidgetOrderDto request,
        CancellationToken cancellationToken = default);

    Task<CheckoutApiResult> CaptureWidgetOrderAsync(
        string providerAlias,
        CaptureWidgetOrderDto request,
        CancellationToken cancellationToken = default);

    Task<CheckoutApiResult> ValidateWorldPayApplePayMerchantAsync(
        ApplePayValidationRequestDto request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-quotes the active basket server-side and patches an in-progress PayPal Express order
    /// (amount, breakdown, and shipping options). Default interface implementation preserves backward compatibility.
    /// </summary>
    Task<CheckoutApiResult> PatchPayPalExpressOrderAsync(
        PatchPayPalExpressOrderDto request,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(CheckoutApiResult.BadRequest(new ExpressQuoteResponseDto
        {
            Success = false,
            IsShippable = false,
            ErrorCode = "NOT_SUPPORTED",
            ErrorMessage = "PayPal Express order patching is not configured."
        }));
}
