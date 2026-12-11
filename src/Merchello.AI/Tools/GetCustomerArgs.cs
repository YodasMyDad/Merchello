using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="GetCustomerTool"/>.
/// </summary>
public sealed record GetCustomerArgs(
    [property: Description("Optional Merchello customer GUID. Provide either customerId or email.")]
    Guid? CustomerId = null,
    [property: Description("Optional customer email address. Used when customerId is omitted.")]
    string? Email = null,
    [property: Description("Maximum number of recent orders to include (0 to 20). Defaults to 10.")]
    int RecentOrdersLimit = 10,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
