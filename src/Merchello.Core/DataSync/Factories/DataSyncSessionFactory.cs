using Merchello.Core.DataSync.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.DataSync.Factories;

public class DataSyncSessionFactory
{
    public DataSyncSession Create(
        DataSyncEntityType entityType,
        string sourceAdapterAlias,
        string originalFileName,
        string artifactFilePath,
        long fileSizeBytes,
        string? requestedByUserId,
        string? requestedByUserName,
        Guid? storeId = null)
    {
        var now = DateTime.UtcNow;
        return new DataSyncSession
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = storeId,
            EntityType = entityType,
            SourceAdapterAlias = sourceAdapterAlias,
            Status = DataSyncSessionStatus.Uploaded,
            OriginalFileName = originalFileName,
            ArtifactFilePath = artifactFilePath,
            FileSizeBytes = fileSizeBytes,
            RequestedByUserId = requestedByUserId,
            RequestedByUserName = requestedByUserName,
            DateCreatedUtc = now,
            DateUpdatedUtc = now
        };
    }
}
