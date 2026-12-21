namespace Merchello.Core.DataSync.Models;

/// <summary>
/// Line item reference inside a serialized <see cref="DataSyncFulfillmentEntry"/>.
/// </summary>
public class DataSyncFulfillmentLineItem
{
    public string? Sku { get; set; }
    public string? Name { get; set; }
    public int Quantity { get; set; } = 1;
}
