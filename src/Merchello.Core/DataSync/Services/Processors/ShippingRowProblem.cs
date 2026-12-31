namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Why a row of a shipping file, or a part of it, was not imported.
/// </summary>
internal sealed record ShippingRowProblem(int RowNumber, string Code, string Field, string Message);
