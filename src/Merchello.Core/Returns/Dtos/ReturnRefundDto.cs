using Merchello.Core.Returns.Models;

namespace Merchello.Core.Returns.Dtos;

/// <summary>
/// One refund that a return sent. A return has more than one when its order was paid with more than one payment.
/// </summary>
public class ReturnRefundDto
{
    /// <summary>Identifies the refund within the return.</summary>
    public int Number { get; set; }
    public Guid? PaymentId { get; set; }
    public string? PaymentMethod { get; set; }

    /// <summary>The reference of the original payment: where to look at the gateway.</summary>
    public string? PaymentTransactionId { get; set; }
    public string? RefundTransactionId { get; set; }
    public decimal Amount { get; set; }
    public string FormattedAmount { get; set; } = string.Empty;
    public ReturnRefundPartStatus Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public string StatusCssClass { get; set; } = string.Empty;
    public DateTime DateSent { get; set; }

    /// <summary>
    /// Whether an unconfirmed refund can be sent again without paying it twice. Otherwise staff have to check the gateway
    /// and record the answer.
    /// </summary>
    public bool CanSendAgain { get; set; }
}
