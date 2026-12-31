namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// An order that was not deleted
/// </summary>
public class DeleteOrderRefusalDto
{
    /// <summary>
    /// The invoice ID
    /// </summary>
    public Guid InvoiceId { get; set; }

    /// <summary>
    /// The invoice number
    /// </summary>
    public string InvoiceNumber { get; set; } = string.Empty;

    /// <summary>
    /// Why it was kept and what to do first
    /// </summary>
    public string Reason { get; set; } = string.Empty;
}
