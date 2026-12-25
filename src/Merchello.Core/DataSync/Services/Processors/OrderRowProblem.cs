namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Why an order of a file, or something in it, was not imported.
/// </summary>
internal sealed record OrderRowProblem(string Code, string Field, string Message);
