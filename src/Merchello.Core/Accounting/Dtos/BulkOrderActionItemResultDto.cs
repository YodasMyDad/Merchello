namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Per-invoice outcome for a bulk order operation.
/// </summary>
public class BulkOrderActionItemResultDto
{
    public Guid InvoiceId { get; set; }
    public string? InvoiceNumber { get; set; }
    public bool Succeeded { get; set; }
    public bool Skipped { get; set; }
    public string? Message { get; set; }

    /// <summary>
    /// The custom status was assigned, but an order was on hold and stays on hold.
    /// </summary>
    public bool StayedOnHold { get; set; }
}
