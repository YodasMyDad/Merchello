using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Parameters;

public class DataSyncImportImageParameters
{
    public required Guid RunId { get; init; }
    public required string Handle { get; init; }
    public int? RowNumber { get; init; }
    public required string Field { get; init; }
    public required string ImageUrl { get; init; }
    public string? AltText { get; init; }
    public required int ParentMediaId { get; init; }
    public bool ContinueOnFailure { get; init; } = true;
    public required List<DataSyncIssue> Issues { get; init; }
    public required Dictionary<string, Guid?> SessionCache { get; init; }
}
