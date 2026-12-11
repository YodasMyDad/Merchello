using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="GetStockAlertsTool"/>.
/// </summary>
public sealed record GetStockAlertsArgs(
    [property: Description("Optional warehouse GUID to restrict stock alerts to a single warehouse.")]
    Guid? WarehouseId = null,
    [property: Description("Maximum number of low-stock items to return (1 to 100). Defaults to 30.")]
    int Limit = 30,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
