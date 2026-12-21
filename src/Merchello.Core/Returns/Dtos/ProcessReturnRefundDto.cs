using Merchello.Core.Returns.Models;

namespace Merchello.Core.Returns.Dtos;

public class ProcessReturnRefundDto
{
    public Guid? PaymentId { get; set; }
    public decimal? RestockingFee { get; set; }
    public decimal? OverrideRefundAmount { get; set; }
    public bool IsManualRefund { get; set; }
    public string? Reason { get; set; }
    public ReturnType? ReturnTypeOverride { get; set; }
    public Guid? GiftCardId { get; set; }
    public Guid? ExchangeInvoiceId { get; set; }
    public string? StaffNotes { get; set; }
}
