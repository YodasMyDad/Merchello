namespace Merchello.Core.DataSync.Services.Parameters;

public class DataSyncGridQueryParameters
{
    public required Guid SessionId { get; init; }
    public string Filter { get; init; } = "all"; // all | errors | warnings | valid
    public string? Search { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
}
