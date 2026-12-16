namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Return / RMA record in a DSAR export (omits internal staff notes).
/// </summary>
public class DsarReturnDto
{
    public Guid Id { get; set; }

    public Guid InvoiceId { get; set; }

    public string RmaNumber { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    public string ReturnType { get; set; } = string.Empty;

    public string CustomerNotes { get; set; } = string.Empty;

    public decimal RefundAmount { get; set; }

    public decimal RestockingFee { get; set; }

    public string CurrencyCode { get; set; } = string.Empty;

    public string? Carrier { get; set; }

    public string? TrackingNumber { get; set; }

    public DateTime DateRequestedUtc { get; set; }

    public DateTime? DateInTransitUtc { get; set; }

    public DateTime? DateCompletedUtc { get; set; }

    public List<DsarReturnLineItemDto> LineItems { get; set; } = [];
}
