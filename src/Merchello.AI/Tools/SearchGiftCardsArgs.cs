using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="SearchGiftCardsTool"/>.
/// </summary>
public sealed record SearchGiftCardsArgs(
    [property: Description("Optional search term matching recipient email, recipient name, or batch number.")]
    string? Search = null,
    [property: Description("Optional status filter: 'Inactive', 'Active', 'Depleted', 'Expired', 'Suspended', or 'Cancelled'.")]
    string? Status = null,
    [property: Description("Optional customer GUID to filter gift cards purchased by or issued to a specific customer.")]
    Guid? CustomerId = null,
    [property: Description("Page number (1-based). Defaults to 1.")]
    int Page = 1,
    [property: Description("Maximum items to return per page (1 to 50). Defaults to 20.")]
    int PageSize = 20,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
