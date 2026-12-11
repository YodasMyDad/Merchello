using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="SearchProductsTool"/>.
/// </summary>
public sealed record SearchProductsArgs(
    [property: Description("Optional search query matching product name or SKU.")]
    string? Search = null,
    [property: Description("Optional stock filter: 'All', 'InStock', 'LowStock', or 'OutOfStock'.")]
    string? StockStatus = null,
    [property: Description("Optional availability filter: 'All', 'Available', or 'Unavailable'.")]
    string? Availability = null,
    [property: Description("Optional minimum price filter in store currency.")]
    decimal? MinPrice = null,
    [property: Description("Optional maximum price filter in store currency.")]
    decimal? MaxPrice = null,
    [property: Description("Page number (1-based). Defaults to 1.")]
    int Page = 1,
    [property: Description("Maximum items to return per page (1 to 50). Defaults to 20.")]
    int PageSize = 20,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
