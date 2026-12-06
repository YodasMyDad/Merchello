using Merchello.Core.Payments.Dtos;

namespace Merchello.Services;

/// <summary>
/// Orchestrates saved/vaulted checkout payment options and charges for authenticated customers.
/// </summary>
public interface ICheckoutSavedPaymentService
{
    /// <summary>
    /// Gets checkout payment providers and the authenticated customer's vaulted payment methods.
    /// </summary>
    Task<CheckoutApiResult> GetPaymentOptionsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Processes payment for an existing checkout invoice using a vaulted payment method.
    /// </summary>
    Task<CheckoutApiResult> ProcessSavedPaymentAsync(
        ProcessSavedPaymentMethodDto request,
        CancellationToken cancellationToken = default);
}
