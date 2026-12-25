namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// The tracking details of a shipment as they are in one place of a file.
/// </summary>
internal sealed record DataSyncTrackingDetails(string? TrackingNumber, string? TrackingCompany, string? TrackingUrl);
