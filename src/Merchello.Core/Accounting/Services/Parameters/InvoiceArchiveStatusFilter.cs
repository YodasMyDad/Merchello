namespace Merchello.Core.Accounting.Services.Parameters;

/// <summary>
/// Filter for invoice archive status in order queries.
/// </summary>
public enum InvoiceArchiveStatusFilter
{
    /// <summary>
    /// Only active (non-archived) invoices (default).
    /// </summary>
    Active = 0,

    /// <summary>
    /// Only archived invoices.
    /// </summary>
    Archived = 1,

    /// <summary>
    /// Both active and archived invoices.
    /// </summary>
    All = 2
}
