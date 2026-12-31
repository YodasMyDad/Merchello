using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Payments.Services.Interfaces;

/// <summary>
/// Clears up refunds that got no clear answer from the payment gateway.
/// </summary>
public interface IUnconfirmedRefundService
{
    /// <summary>
    /// The payments of an invoice with a refund that staff have to answer.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetPaymentsToAnswerAsync(Guid invoiceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Carries out what staff decided about one refund.
    /// </summary>
    /// <param name="parameters">The refund and the decision.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The recorded refund, or null when it was not made.</returns>
    Task<CrudResult<Payment?>> ResolveAsync(ResolveUnconfirmedRefundParameters parameters, CancellationToken cancellationToken = default);
}
