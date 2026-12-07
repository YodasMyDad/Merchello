using Merchello.Core.DataSync.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.DataSync.Factories;

public class DataSyncRunRecordFactory
{
    public DataSyncRunRecord Create(
        Guid runId,
        string entityKind,
        Guid entityId,
        DataSyncRecordAction action,
        string? externalKey = null)
    {
        return new DataSyncRunRecord
        {
            Id = GuidExtensions.NewSequentialGuid,
            RunId = runId,
            EntityKind = entityKind,
            EntityId = entityId,
            Action = action,
            ExternalKey = externalKey is { Length: > 300 } ? externalKey[..300] : externalKey,
            DateCreatedUtc = DateTime.UtcNow
        };
    }
}
