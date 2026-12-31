using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Accounting.Services.Interfaces;

/// <summary>
/// Shows staff why an order is on hold, and lets them release or place a hold.
/// </summary>
public interface IOrderHoldService
{
    /// <summary>
    /// The holds on an invoice's orders. Orders that are not on hold are left out.
    /// </summary>
    Task<IReadOnlyList<OrderHold>> GetHoldsAsync(Guid invoiceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ends a hold. The order goes to <see cref="OrderHold.ReleaseStatus"/>, or to the status that the caller names, and
    /// everything that waited for it starts once.
    /// </summary>
    /// <returns>
    /// The order's status afterwards. A warning without a result means that nothing was changed, because somebody else
    /// changed the order first or there is a warning the person has not seen.
    /// </returns>
    Task<CrudResult<OrderStatus?>> ReleaseAsync(ReleaseOrderHoldParameters parameters, CancellationToken cancellationToken = default);

    /// <summary>
    /// Puts an order on hold until staff release it. This also takes over a hold that would otherwise end by itself.
    /// </summary>
    /// <returns>As for <see cref="ReleaseAsync"/>.</returns>
    Task<CrudResult<OrderStatus?>> PlaceAsync(PlaceOrderHoldParameters parameters, CancellationToken cancellationToken = default);
}
