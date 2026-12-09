namespace Merchello.Core.Tax.Providers.Models;

/// <summary>
/// Request model for voiding or deleting a tax transaction when an invoice is cancelled.
/// </summary>
public class TaxTransactionVoidRequest
{
    /// <summary>
    /// Merchello invoice identifier.
    /// </summary>
    public required Guid InvoiceId { get; init; }

    /// <summary>
    /// Unique invoice reference number.
    /// </summary>
    public required string InvoiceNumber { get; init; }

    /// <summary>
    /// Provider transaction identifier to void (recorded transaction ID or initial document code).
    /// </summary>
    public required string TransactionId { get; init; }

    /// <summary>
    /// Optional reason the invoice was cancelled.
    /// </summary>
    public string? Reason { get; init; }
}
