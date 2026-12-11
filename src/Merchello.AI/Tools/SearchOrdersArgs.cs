using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="SearchOrdersTool"/>.
/// </summary>
public sealed record SearchOrdersArgs(
    [property: Description("Optional search term matching invoice number, customer name, email, or postal code.")]
    string? Search = null,
    [property: Description("Optional payment status filter: 'All', 'Paid', or 'Unpaid'.")]
    string? PaymentStatus = null,
    [property: Description("Optional fulfillment status filter: 'All', 'Fulfilled', or 'Unfulfilled'.")]
    string? FulfillmentStatus = null,
    [property: Description("Optional customer GUID to filter orders for a specific customer.")]
    Guid? CustomerId = null,
    [property: Description("Optional source type filter (e.g. 'web', 'ucp', 'api', 'pos', 'draft').")]
    string? SourceType = null,
    [property: Description("Optional start date filter in ISO-8601 format (yyyy-MM-dd).")]
    string? FromDate = null,
    [property: Description("Optional end date filter in ISO-8601 format (yyyy-MM-dd).")]
    string? ToDate = null,
    [property: Description("Page number (1-based). Defaults to 1.")]
    int Page = 1,
    [property: Description("Maximum items to return per page (1 to 50). Defaults to 20.")]
    int PageSize = 20,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
