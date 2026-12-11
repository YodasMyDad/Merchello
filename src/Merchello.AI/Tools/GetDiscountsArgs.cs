using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="GetDiscountsTool"/>.
/// </summary>
public sealed record GetDiscountsArgs(
    [property: Description("Optional search term matching discount name or voucher code.")]
    string? Search = null,
    [property: Description("Optional status filter: 'Draft', 'Active', 'Scheduled', 'Expired', or 'Disabled'.")]
    string? Status = null,
    [property: Description("Page number (1-based). Defaults to 1.")]
    int Page = 1,
    [property: Description("Maximum items to return per page (1 to 50). Defaults to 20.")]
    int PageSize = 20,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
