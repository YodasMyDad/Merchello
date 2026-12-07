namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Invoice note included in a DSAR export (restricted to customer-visible notes by default).
/// </summary>
public class DsarInvoiceNoteDto
{
    public DateTime DateCreatedUtc { get; set; }

    public bool VisibleToCustomer { get; set; }

    public string? Description { get; set; }
}
