namespace Merchello.Core.Accounting.Models;

/// <summary>
/// Which invoices were deleted, and which were not.
/// </summary>
public class InvoiceDeletionResult
{
    /// <summary>The number of invoices that were deleted.</summary>
    public int DeletedCount { get; init; }

    /// <summary>The invoices that were kept, with the reason.</summary>
    public IReadOnlyList<InvoiceDeletionRefusal> Refused { get; init; } = [];
}
