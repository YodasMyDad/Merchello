using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="SearchCustomersTool"/>.
/// </summary>
public sealed record SearchCustomersArgs(
    [property: Description("Optional search term matching customer name or email address.")]
    string? Search = null,
    [property: Description("Page number (1-based). Defaults to 1.")]
    int Page = 1,
    [property: Description("Maximum items to return per page (1 to 50). Defaults to 20.")]
    int PageSize = 20,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
