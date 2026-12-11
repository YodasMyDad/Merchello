using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="SearchDraftOrdersTool"/>.
/// </summary>
public sealed record SearchDraftOrdersArgs(
    [property: Description("Optional search term matching draft number, customer email, PO number, or notes.")]
    string? Search = null,
    [property: Description("Optional status filter: 'Open', 'LinkSent', 'Completed', 'Expired', or 'Cancelled'.")]
    string? Status = null,
    [property: Description("Optional customer GUID to filter draft orders for a specific customer.")]
    Guid? CustomerId = null,
    [property: Description("Page number (1-based). Defaults to 1.")]
    int Page = 1,
    [property: Description("Maximum items to return per page (1 to 50). Defaults to 20.")]
    int PageSize = 20,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
