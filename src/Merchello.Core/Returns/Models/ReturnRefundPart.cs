namespace Merchello.Core.Returns.Models;

/// <summary>
/// The refund of one payment, as part of a <see cref="ReturnRefundPlan"/>.
/// </summary>
internal sealed class ReturnRefundPart
{
    /// <summary>Counts the refunds of a return. The idempotency key is made from it, so it is never reused.</summary>
    public int Number { get; set; }

    public Guid PaymentId { get; set; }

    public decimal Amount { get; set; }

    /// <summary>
    /// Paid back by hand, because no gateway can make it. It is recorded once staff confirm it, so a missing record means
    /// that it still has to be confirmed.
    /// </summary>
    public bool IsManual { get; set; }

    public ReturnRefundPartStatus Status { get; set; }

    /// <summary>The recorded refund, when there is one.</summary>
    public Guid? RefundPaymentId { get; set; }

    public DateTime SentUtc { get; set; }

    /// <summary>
    /// The reason that the gateway got. A repeat has to be the same request, because a gateway refuses a known key with
    /// other content. Null when it is not known any more: then the refund cannot be sent again. Staff type it, so it is
    /// removed when the customer is erased.
    /// </summary>
    public string? Reason { get; set; }
}
