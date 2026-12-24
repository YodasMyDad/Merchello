using Merchello.Core.Returns.Models;
using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.Returns.Services.Parameters;

public class ProcessReturnRefundParameters
{
    public required Guid ReturnId { get; init; }

    /// <summary>
    /// Refunds only this payment. Without it, the refund is divided over the payments of the order: the one with the
    /// most left to refund first, then the oldest.
    /// </summary>
    public Guid? PaymentId { get; init; }
    public decimal? RestockingFee { get; init; }
    public decimal? OverrideRefundAmount { get; init; }

    /// <summary>Staff paid the whole refund back by hand: it is only recorded.</summary>
    public bool IsManualRefund { get; init; }

    /// <summary>
    /// What staff paid back by hand, of a refund that is partly made by a gateway. It must be the amount that
    /// <c>PreviewRefundAsync</c> gives. Without it, the gateway's part is refunded, the result has a warning that names the
    /// rest, and the return stays in Processing until the rest is confirmed.
    /// </summary>
    public decimal? ManualAmountPaid { get; init; }
    public string? Reason { get; init; }
    public ReturnType? ReturnTypeOverride { get; init; }
    public Guid? GiftCardId { get; init; }
    public Guid? ExchangeInvoiceId { get; init; }
    public string? StaffNotes { get; init; }
    public IUser? AuthorizingUser { get; init; }
    public string? PerformedBy { get; init; }

    /// <summary>
    /// What to do with refunds of this return that got no clear answer. One that is not listed is sent again with the
    /// same idempotency key.
    /// </summary>
    public IReadOnlyList<UnconfirmedRefundDecision> UnconfirmedRefunds { get; init; } = [];
}
