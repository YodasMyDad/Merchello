using Merchello.Core.Checkout.Dtos;

namespace Merchello.Core.Checkout.Services.Interfaces;

/// <summary>
/// Builds order confirmation views and instant download payloads for completed checkout invoices.
/// </summary>
public interface IOrderConfirmationService
{
    /// <summary>
    /// Gets order confirmation details for display on the confirmation page, including instant
    /// digital download links when the invoice is paid and active.
    /// </summary>
    Task<OrderConfirmationDto?> GetOrderConfirmationAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default);
}
