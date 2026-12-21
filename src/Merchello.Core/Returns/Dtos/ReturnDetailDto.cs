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
    public List<string> Warnings { get; set; } = [];
}
