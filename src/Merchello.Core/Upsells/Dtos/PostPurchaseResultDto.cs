namespace Merchello.Core.Upsells.Dtos;

/// <summary>
/// Result of adding a post-purchase upsell item to an existing order.
/// </summary>
public class PostPurchaseResultDto
{
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// True when the payment is still being processed. The item is not on the order yet, and it must not be paid for again.
    /// </summary>
    public bool IsPending { get; set; }

    public string? PaymentTransactionId { get; set; }
    public decimal AmountCharged { get; set; }
    public string FormattedAmountCharged { get; set; } = string.Empty;
    public Guid? AddedLineItemId { get; set; }
}
