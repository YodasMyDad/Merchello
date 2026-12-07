using Merchello.Core.DataSync.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.DataSync.Factories;

public class DataSyncMappingPresetFactory
{
    public DataSyncMappingPreset Create(
        string name,
        DataSyncEntityType entityType,
        string sourceAdapterAlias,
        string columnMappingsJson,
        string? optionsJson)
    {
        var now = DateTime.UtcNow;
        return new DataSyncMappingPreset
        {
            Id = GuidExtensions.NewSequentialGuid,
            Name = name.Trim(),
            EntityType = entityType,
            SourceAdapterAlias = sourceAdapterAlias,
            ColumnMappingsJson = columnMappingsJson,
            OptionsJson = optionsJson,
            DateCreatedUtc = now,
            DateUpdatedUtc = now
        };
    }
}
