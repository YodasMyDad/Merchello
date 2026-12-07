using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Parameters;

public class CreateDataSyncUploadSessionParameters
{
    public required Stream Content { get; init; }
    public required string FileName { get; init; }
    public DataSyncEntityType? EntityType { get; init; }
    public string? SourceAdapterAlias { get; init; }
    public string? RequestedByUserId { get; init; }
    public string? RequestedByUserName { get; init; }
}
