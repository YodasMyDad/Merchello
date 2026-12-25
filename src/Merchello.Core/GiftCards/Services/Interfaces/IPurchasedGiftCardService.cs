using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.GiftCards.Services.Interfaces;

/// <summary>
/// Issues the gift cards that were bought on an invoice.
/// </summary>
public interface IPurchasedGiftCardService
{
    /// <summary>
    /// Issues every bought card that may be issued now, and tells staff on the invoice why the others are not. Safe to
    /// call again.
    /// </summary>
    Task IssueAsync(Guid invoiceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The cards that staff can issue: a refund may have been for them, or they could not be saved. Empty for an invoice
    /// of another store.
    /// </summary>
    Task<IReadOnlyList<WaitingGiftCard>> GetWaitingAsync(Guid invoiceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Issues one card of <see cref="GetWaitingAsync"/>, once. The result has no card and a warning when it was issued
    /// already, or when its order or payment changed.
    /// </summary>
    Task<CrudResult<GiftCard>> IssueWaitingAsync(IssueWaitingGiftCardParameters parameters, CancellationToken cancellationToken = default);
}
