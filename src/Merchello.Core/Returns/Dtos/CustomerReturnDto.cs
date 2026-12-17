using Merchello.Core.Returns.Models;

namespace Merchello.Core.Returns.Dtos;

/// <summary>
/// Customer-facing Return (RMA) DTO for the storefront Account Portal (omits internal staff notes and approver details).
/// </summary>
public class CustomerReturnDto
{
    public Guid Id { get; set; }
    public Guid InvoiceId { get; set; }
    public string InvoiceNumber { get; set; } = string.Empty;
    public string RmaNumber { get; set; } = string.Empty;
    public ReturnStatus Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public string StatusCssClass { get; set; } = string.Empty;
    public ReturnType ReturnType { get; set; }
    public string ReturnTypeLabel { get; set; } = string.Empty;
    public string CustomerNotes { get; set; } = string.Empty;
    public string? RejectionReason { get; set; }
    public string? CancellationReason { get; set; }
    public string? Carrier { get; set; }
    public string? TrackingNumber { get; set; }
    public decimal RefundAmount { get; set; }
    public string FormattedRefundAmount { get; set; } = string.Empty;
    public decimal RestockingFee { get; set; }
    public string FormattedRestockingFee { get; set; } = string.Empty;
    public string? ReturnAddress { get; set; }
    public string CurrencyCode { get; set; } = "USD";
    public string CurrencySymbol { get; set; } = "$";
    public bool CanSubmitTracking { get; set; }
    public bool CanCancel { get; set; }
    public DateTime DateRequested { get; set; }
    public DateTime? DateApproved { get; set; }
    public DateTime? DateRejected { get; set; }
    public DateTime? DateInTransit { get; set; }
    public DateTime? DateReceived { get; set; }
    public DateTime? DateCompleted { get; set; }
    public DateTime? DateCancelled { get; set; }
    public List<CustomerReturnLineItemDto> LineItems { get; set; } = [];
}
