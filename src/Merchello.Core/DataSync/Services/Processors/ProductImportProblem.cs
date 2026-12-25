namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Something in the file that the import leaves out, with the reason.
/// </summary>
internal sealed record ProductImportProblem(string Code, string Message, int RowNumber, string? Field = null, bool IsError = false);
