using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="SearchReturnsTool"/>.
/// </summary>
public sealed record SearchReturnsArgs(
    [property: Description("Optional search term matching RMA number, invoice number, tracking number, or customer.")]
    string? Search = null,
    [property: Description("Optional status filter: 'Requested', 'Pending', 'Approved', 'Rejected', 'InTransit', 'Received', 'Processing', 'Completed', or 'Cancelled'.")]
    string? Status = null,
    [property: Description("Optional return type filter: 'Refund', 'Exchange', or 'StoreCredit'.")]
    string? ReturnType = null,
    [property: Description("Optional invoice GUID to filter returns for a specific order/invoice.")]
    Guid? InvoiceId = null,
    [property: Description("Optional customer GUID to filter returns for a specific customer.")]
    Guid? CustomerId = null,
    [property: Description("Page number (1-based). Defaults to 1.")]
    int Page = 1,
    [property: Description("Maximum items to return per page (1 to 50). Defaults to 20.")]
    int PageSize = 20,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
