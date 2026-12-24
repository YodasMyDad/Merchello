using Merchello.Core.Accounting.Models;

namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// What <see cref="PurchasedGiftCards"/> decided for one invoice.
/// </summary>
/// <param name="Invoice">The invoice, with its orders and payments.</param>
/// <param name="ToIssue">The cards to issue now.</param>
/// <param name="Unclear">Cards that a refund may have been for. Only staff can issue them.</param>
/// <param name="RefundedAmount">The refund that staff are asked about: the part that no return or cancelled order explains.</param>
/// <param name="RefundIds">The payment ids of all refunds and chargebacks.</param>
/// <param name="Notes">For staff: which cards are not issued, why, and what to do.</param>
internal sealed record PurchasedGiftCardPlan(
    Invoice Invoice,
    IReadOnlyList<PurchasedGiftCard> ToIssue,
    IReadOnlyList<PurchasedGiftCard> Unclear,
    decimal RefundedAmount,
    IReadOnlyCollection<Guid> RefundIds,
    IReadOnlyList<string> Notes);
