namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// A refund that was sent to a payment gateway and got no clear answer.
/// </summary>
public class UnconfirmedRefundDto
{
    public Guid Id { get; set; }

    /// <summary>
    /// The payment that may have been refunded.
    /// </summary>
    public Guid PaymentId { get; set; }

    public string? ProviderAlias { get; set; }

    public decimal Amount { get; set; }

    public string? FormattedAmount { get; set; }

    /// <summary>
    /// When it was first sent.
    /// </summary>
    public DateTime SentUtc { get; set; }

    /// <summary>
    /// The gateway is being asked at this moment, so there is nothing to decide yet.
    /// </summary>
    public bool IsBeingSent { get; set; }

    /// <summary>
    /// The gateway still recognises the same request, so it can be sent again without paying twice.
    /// </summary>
    public bool CanSendAgain { get; set; }

    /// <summary>
    /// A return sent it, so the answer is recorded on the return.
    /// </summary>
    public bool IsReturnRefund { get; set; }

    /// <summary>
    /// The current user started it and has a refund limit, so someone else who may refund payments has to state that it was
    /// not made.
    /// </summary>
    public bool NotRefundedNeedsColleague { get; set; }
}
