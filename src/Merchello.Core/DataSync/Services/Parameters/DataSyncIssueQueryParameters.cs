using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Parameters;

public class DataSyncIssueQueryParameters
{
    public required Guid RunId { get; init; }
    public DataSyncIssueSeverity? Severity { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 100;
}
