using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.DataSync.Models;

public class DataSyncRunRecord
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;
    public Guid RunId { get; set; }
    public virtual DataSyncRun? Run { get; set; }

    public string EntityKind { get; set; } = string.Empty;
    public Guid EntityId { get; set; }
    public DataSyncRecordAction Action { get; set; }
    public string? ExternalKey { get; set; }
    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;
}
