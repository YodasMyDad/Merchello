using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Payments.Dtos;

namespace Merchello.Services;

public interface ICheckoutPaymentsOrchestrationService
{
    Task<IReadOnlyCollection<PaymentMethodDto>> GetPaymentMethodsAsync(CancellationToken ct = default);

    Task<CheckoutApiResult> CreatePaymentSessionAsync(
        Guid invoiceId,
        InitiatePaymentDto request,
        CancellationToken ct = default);

    Task<PaymentReturnResultDto> HandleReturnAsync(
        PaymentReturnQueryDto query,
        CancellationToken ct = default);

    Task<PaymentReturnResultDto> HandleCancelAsync(
        PaymentReturnQueryDto query,
        CancellationToken ct = default);

    Task<CheckoutApiResult> InitiatePaymentAsync(
        InitiatePaymentDto request,
        CancellationToken ct = default);

    Task<CheckoutApiResult> ProcessPaymentAsync(
        ProcessPaymentDto request,
        CancellationToken ct = default);

    Task<CheckoutApiResult> ProcessDirectPaymentAsync(
        ProcessDirectPaymentDto request,
        CancellationToken ct = default);

    Task<IReadOnlyCollection<ExpressCheckoutMethodDto>> GetExpressCheckoutMethodsAsync(
        CancellationToken ct = default);

    Task<CheckoutApiResult> ProcessExpressCheckoutAsync(
        ExpressCheckoutRequestDto request,
        CancellationToken ct = default);

    Task<ExpressCheckoutConfigDto> GetExpressCheckoutConfigAsync(CancellationToken ct = default);

    Task<ExpressCheckoutConfigDto> BuildExpressConfigFromBasketAsync(Basket basket, CancellationToken ct = default);

    Task<CheckoutApiResult> QuoteExpressCheckoutAsync(
        ExpressQuoteRequestDto request,
        CancellationToken ct = default);

    Task<CheckoutApiResult> CreateExpressPaymentIntentAsync(
        ExpressPaymentIntentRequestDto request,
        CancellationToken ct = default);

    Task<CheckoutApiResult> CreateWidgetOrderAsync(
        string providerAlias,
        CreateWidgetOrderDto request,
        CancellationToken ct = default);

    Task<CheckoutApiResult> CaptureWidgetOrderAsync(
        string providerAlias,
        CaptureWidgetOrderDto request,
        CancellationToken ct = default);

    Task<CheckoutApiResult> ValidateWorldPayApplePayMerchantAsync(
        ApplePayValidationRequestDto request,
        CancellationToken ct = default);

    Task<CheckoutApiResult> GetPaymentOptionsAsync(CancellationToken ct = default);

    Task<CheckoutApiResult> ProcessSavedPaymentAsync(
        ProcessSavedPaymentMethodDto request,
        CancellationToken ct = default);

    /// <summary>
    /// Completes a zero-value ($0.00) checkout order after server-side total re-verification.
    /// Default interface implementation preserves backward compatibility.
    /// </summary>
    Task<CheckoutApiResult> CompleteZeroTotalCheckoutAsync(
        CompleteZeroTotalCheckoutDto? request = null,
        CancellationToken ct = default) =>
        Task.FromResult(CheckoutApiResult.BadRequest("Zero-value checkout is not configured."));

    /// <summary>
    /// Selects the active payment method in the checkout session and recalculates basket totals
    /// (including any configured payment method fee).
    /// Default interface implementation preserves backward compatibility.
    /// </summary>
    Task<CheckoutApiResult> SelectPaymentMethodAsync(
        SelectPaymentMethodDto request,
        CancellationToken ct = default) =>
        Task.FromResult(CheckoutApiResult.BadRequest("Payment method selection is not configured."));

    /// <summary>
    /// Changes the "save payment method" choice on the checkout's current payment session in place, for providers
    /// that support it (<see cref="Core.Payments.Providers.Interfaces.IPaymentSessionVaultUpdateProvider"/>), so the
    /// provider's form does not have to be reloaded.
    /// Default interface implementation preserves backward compatibility.
    /// </summary>
    Task<CheckoutApiResult> UpdatePaymentSessionVaultAsync(
        UpdatePaymentSessionVaultDto request,
        CancellationToken ct = default) =>
        Task.FromResult(CheckoutApiResult.BadRequest(new UpdatePaymentSessionVaultResultDto
        {
            Success = false,
            ErrorMessage = "Updating a payment session in place is not configured."
        }));

    /// <summary>
    /// Re-quotes the active basket server-side and patches an in-progress PayPal Express order.
    /// Default interface implementation preserves backward compatibility.
    /// </summary>
    Task<CheckoutApiResult> PatchPayPalExpressOrderAsync(
        PatchPayPalExpressOrderDto request,
        CancellationToken ct = default) =>
        Task.FromResult(CheckoutApiResult.BadRequest(new ExpressQuoteResponseDto
        {
            Success = false,
            IsShippable = false,
            ErrorCode = "NOT_SUPPORTED",
            ErrorMessage = "PayPal Express order patching is not configured."
        }));
}
