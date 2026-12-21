namespace Merchello.Core.DataSync.Models;

/// <summary>
/// Represents one fulfillment / tracking parcel imported from or exported to an external store
/// (serialized into the optional <c>Merchello:FulfillmentsJson</c> DataSync column).
/// </summary>
public class DataSyncFulfillmentEntry
{
    public string? ExternalId { get; set; }
    public DateTime? FulfilledAtUtc { get; set; }
    public DateTime? DeliveredAtUtc { get; set; }
    public string? Status { get; set; }
    public string? TrackingNumber { get; set; }
    public string? TrackingCompany { get; set; }
    public string? TrackingUrl { get; set; }
    public List<DataSyncFulfillmentLineItem> Items { get; set; } = [];
}
