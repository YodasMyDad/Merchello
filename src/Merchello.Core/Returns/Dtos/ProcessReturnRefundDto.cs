using Merchello.Core.Returns.Models;

namespace Merchello.Core.Returns.Dtos;

public class ProcessReturnRefundDto
{
    /// <summary>Refunds only this payment. Without it, the refund is divided over the payments of the order.</summary>
    public Guid? PaymentId { get; set; }
    public decimal? RestockingFee { get; set; }
    public decimal? OverrideRefundAmount { get; set; }

    /// <summary>Staff paid the whole refund back by hand: it is only recorded.</summary>
    public bool IsManualRefund { get; set; }

    /// <summary>
    /// What staff paid back by hand, of a refund that is partly made by a gateway. Without it, the gateway's part is
    /// refunded and the return stays open until the rest is confirmed.
    /// </summary>
    public decimal? ManualAmountPaid { get; set; }
    public string? Reason { get; set; }
    public ReturnType? ReturnTypeOverride { get; set; }
    public Guid? GiftCardId { get; set; }
    public Guid? ExchangeInvoiceId { get; set; }
    public string? StaffNotes { get; set; }

    /// <summary>What to do with refunds that got no clear answer. One that is not listed is sent again.</summary>
    public List<UnconfirmedRefundDecisionDto>? UnconfirmedRefunds { get; set; }
}
