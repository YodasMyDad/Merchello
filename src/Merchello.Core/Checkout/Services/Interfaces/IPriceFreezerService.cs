using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Services.Parameters;

namespace Merchello.Core.Checkout.Services.Interfaces;

/// <summary>
/// Freezes and thaws basket line item unit prices when store-level basket price freezing is enabled.
/// </summary>
public interface IPriceFreezerService
{
    /// <summary>
    /// Captures and freezes a unit price on a basket line item.
    /// </summary>
    void FreezePrice(LineItem lineItem, decimal unitPrice, DateTime? utcNow = null);

    /// <summary>
    /// Returns true if the line item currently has a non-expired frozen price.
    /// </summary>
    bool IsPriceFreezeActive(LineItem lineItem, int durationMinutes, DateTime? utcNow = null);

    /// <summary>
    /// Thaws expired (or all, when Force = true) frozen prices on a basket's line items.
    /// Returns the number of line items thawed.
    /// </summary>
    Task<int> ThawPricesAsync(ThawPricesParameters parameters, CancellationToken cancellationToken = default);
}
