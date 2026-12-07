using Merchello.Core.DataSync.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.DataSync.Factories;

public class DataSyncRunFactory
{
    public DataSyncRun CreateImportRun(
        DataSyncSession session,
        string? optionsJson,
        string? requestedByUserId,
        string? requestedByUserName)
    {
        return new DataSyncRun
        {
            Id = GuidExtensions.NewSequentialGuid,
            SessionId = session.Id,
            Direction = DataSyncDirection.Import,
            EntityType = session.EntityType,
            SourceAdapterAlias = session.SourceAdapterAlias,
            Status = DataSyncRunStatus.Queued,
            CurrentStage = DataSyncStage.Import,
            StageMessage = "Queued for processing",
            InputFileName = session.OriginalFileName,
            InputFilePath = session.ArtifactFilePath,
            TotalItems = session.DistinctEntityCount > 0 ? session.DistinctEntityCount : session.TotalRows,
            OptionsJson = optionsJson,
            RequestedByUserId = requestedByUserId,
            RequestedByUserName = requestedByUserName,
            DateCreatedUtc = DateTime.UtcNow
        };
    }

    public DataSyncRun CreateExportRun(
        DataSyncEntityType entityType,
        string sourceAdapterAlias,
        string? optionsJson,
        string? requestedByUserId,
        string? requestedByUserName)
    {
        return new DataSyncRun
        {
            Id = GuidExtensions.NewSequentialGuid,
            Direction = DataSyncDirection.Export,
            EntityType = entityType,
            SourceAdapterAlias = sourceAdapterAlias,
            Status = DataSyncRunStatus.Queued,
            CurrentStage = DataSyncStage.Export,
            StageMessage = "Queued for export",
            OptionsJson = optionsJson,
            RequestedByUserId = requestedByUserId,
            RequestedByUserName = requestedByUserName,
            DateCreatedUtc = DateTime.UtcNow
        };
    }
}
