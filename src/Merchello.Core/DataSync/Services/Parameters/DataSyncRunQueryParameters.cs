using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Parameters;

public class DataSyncRunQueryParameters
{
    public DataSyncEntityType? EntityType { get; init; }
    public DataSyncDirection? Direction { get; init; }
    public DataSyncRunStatus? Status { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 20;
}
