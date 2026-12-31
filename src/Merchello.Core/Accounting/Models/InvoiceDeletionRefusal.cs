namespace Merchello.Core.Accounting.Models;

/// <summary>
/// An invoice that was not deleted.
/// </summary>
public class InvoiceDeletionRefusal
{
    /// <summary>The invoice.</summary>
    public required Guid InvoiceId { get; init; }

    /// <summary>Its number.</summary>
    public required string InvoiceNumber { get; init; }

    /// <summary>Why it was kept and what to do first, in English.</summary>
    public required string Reason { get; init; }
}
