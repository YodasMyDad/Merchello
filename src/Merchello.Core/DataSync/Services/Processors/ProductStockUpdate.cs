namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// What a row changes about the stock of a variant. Quantity and tracking are independent of each other.
/// </summary>
/// <param name="WarehouseId">The only warehouse that has the variant, or null when it has no stock row yet.</param>
/// <param name="Quantity">The new stock on hand, or null to keep it.</param>
/// <param name="ExportedOnHand">The stock on hand when our export wrote the file.</param>
/// <param name="KnownOnHand">The stock on hand when the import started, which the quantity was compared with.</param>
/// <param name="TrackStock">Turns stock tracking on or off in <paramref name="TrackedWarehouseIds"/>.</param>
internal sealed record ProductStockUpdate(
    Guid? WarehouseId,
    int? Quantity,
    int? ExportedOnHand,
    int KnownOnHand,
    bool? TrackStock,
    IReadOnlyList<Guid> TrackedWarehouseIds);
