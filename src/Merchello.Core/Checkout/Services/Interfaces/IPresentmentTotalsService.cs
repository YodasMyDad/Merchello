using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Parameters;

namespace Merchello.Core.Checkout.Services.Interfaces;

/// <summary>
/// The one calculation of what a shopper pays in their own currency, before there is an invoice.
/// </summary>
public interface IPresentmentTotalsService
{
    /// <summary>
    /// Calculates the amounts that the invoice of the basket will have.
    /// </summary>
    Task<PresentmentTotals> CalculateAsync(PresentmentTotalsParameters parameters, CancellationToken cancellationToken = default);
}
