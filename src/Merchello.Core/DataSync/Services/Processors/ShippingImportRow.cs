using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// A row of a shipping file with the warehouse and the option it belongs to.
/// </summary>
/// <param name="ProblemCode">Set when the row cannot be imported, because it does not say what it belongs to.</param>
internal sealed record ShippingImportRow(
    Guid WarehouseId,
    string OptionName,
    string? OptionKey,
    DataSyncMappedRow Row,
    string? ProblemCode = null,
    string? ProblemField = null,
    string? Problem = null);
