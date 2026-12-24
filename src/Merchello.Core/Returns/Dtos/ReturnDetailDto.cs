namespace Merchello.Core.Returns.Dtos;

public class ReturnDetailDto : ReturnDto
{
    public string CustomerNotes { get; set; } = string.Empty;
    public string? StaffNotes { get; set; }
    public string? ApprovedBy { get; set; }
    public string? RejectionReason { get; set; }
    public string? CancellationReason { get; set; }
    public string? Carrier { get; set; }
    public string? TrackingNumber { get; set; }
    public string StoreCurrencyCode { get; set; } = "USD";
    public string StoreCurrencySymbol { get; set; } = "$";
    public decimal? PricingExchangeRate { get; set; }
    public string? FormattedRefundAmountInStoreCurrency { get; set; }
    public string FormattedRestockingFee { get; set; } = string.Empty;
    public bool PricesIncludeTax { get; set; }
    public Guid? RefundPaymentId { get; set; }
    public string? RefundTransactionId { get; set; }
    public Guid? GiftCardId { get; set; }
    public string? GiftCardMaskedCode { get; set; }
    public Guid? ExchangeInvoiceId { get; set; }
    public string? ExchangeInvoiceNumber { get; set; }
    public decimal DefaultRestockingFeePercentage { get; set; }
    public bool AutoRestockResellableByDefault { get; set; } = true;
    public decimal RemainingUnsettledInvoiceAmount { get; set; }
    public string FormattedRemainingUnsettledInvoiceAmount { get; set; } = string.Empty;
    public bool CanApprove { get; set; }
    public bool CanReject { get; set; }
    public bool CanMarkInTransit { get; set; }
    public bool CanReceive { get; set; }
    public bool CanRestock { get; set; }
    public bool CanRefund { get; set; }
    public bool CanCancel { get; set; }
    public List<ReturnLineItemDto> LineItems { get; set; } = [];
    public List<ReturnRefundablePaymentDto> RefundablePayments { get; set; } = [];
    public List<ReturnCustomerGiftCardDto> CustomerStoreCreditCards { get; set; } = [];

    /// <summary>The refunds this return sent, in the order they were sent.</summary>
    public List<ReturnRefundDto> Refunds { get; set; } = [];

    /// <summary>What was refunded for this return and recorded, also when its refund is not finished.</summary>
    public decimal RefundedAmount { get; set; }
    public string FormattedRefundedAmount { get; set; } = string.Empty;

    /// <summary>What is left of a refund that was started: failed, not sent yet, or not confirmed.</summary>
    public decimal OpenRefundAmount { get; set; }
    public string FormattedOpenRefundAmount { get; set; } = string.Empty;

    /// <summary>A refund was sent, but the gateway gave no clear answer. It counts as refunded until staff checked it.</summary>
    public bool HasUnconfirmedRefund { get; set; }

    /// <summary>The part of the open refund that no gateway can make and staff did not confirm as paid back by hand yet.</summary>
    public decimal ManualAmountDue { get; set; }
    public string FormattedManualAmountDue { get; set; } = string.Empty;

    /// <summary>What was refunded on the invoice since the return was requested, but not by a return.</summary>
    public decimal RefundedElsewhereAmount { get; set; }
    public string FormattedRefundedElsewhereAmount { get; set; } = string.Empty;
    public List<string> Warnings { get; set; } = [];
}
