using Merchello.Core.Accounting.Models;
using Merchello.Core.GiftCards.Models;

namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// What <see cref="PurchasedGiftCardReview"/> decided for one invoice.
/// </summary>
/// <param name="Invoice">The invoice, with its orders and payments.</param>
/// <param name="Cards">Every issued card that is not cancelled or expired.</param>
/// <param name="CancelledOrderCards">The ids of cards whose order is cancelled.</param>
/// <param name="SamePriceCards">The ids of cards that the customer keeps, although a refund has exactly their price.</param>
/// <param name="RefundIds">The payment ids of everything that went back to the customer: refunds and lost disputes.</param>
/// <param name="UnexplainedAmount">The part of that money that staff are asked about: what no return or cancelled order explains.</param>
/// <param name="ReturnedAs">"refund", "chargeback" or "refund and chargeback", for texts.</param>
internal sealed record PurchasedGiftCardReviewResult(
    Invoice Invoice,
    IReadOnlyList<(GiftCard Card, PurchasedGiftCardVerdict Verdict)> Cards,
    IReadOnlySet<Guid> CancelledOrderCards,
    IReadOnlySet<Guid> SamePriceCards,
    IReadOnlyCollection<Guid> RefundIds,
    decimal UnexplainedAmount,
    string ReturnedAs);
