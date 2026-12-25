namespace Merchello.Core.Returns.Dtos;

/// <summary>
/// The refund of one payment, as part of a <see cref="ReturnRefundPreviewDto"/>.
/// </summary>
public class ReturnRefundPreviewPartDto
{
    public Guid PaymentId { get; set; }
    public string? PaymentMethod { get; set; }
    public string? PaymentTransactionId { get; set; }
    public decimal Amount { get; set; }
    public string FormattedAmount { get; set; } = string.Empty;

    /// <summary>Staff have to pay it back by hand.</summary>
    public bool IsManual { get; set; }
}
