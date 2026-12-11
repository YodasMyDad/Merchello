using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="GetSalesAnalyticsTool"/>.
/// </summary>
public sealed record GetSalesAnalyticsArgs(
    [property: Description("Number of days to look back from today (UTC), from 1 to 365. Defaults to 30 when startDate/endDate are omitted.")]
    int? Days = null,
    [property: Description("Optional inclusive start date in ISO-8601 format (yyyy-MM-dd).")]
    string? StartDate = null,
    [property: Description("Optional inclusive end date in ISO-8601 format (yyyy-MM-dd).")]
    string? EndDate = null,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
