using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Interfaces;

public interface IDataSyncValidator
{
    Task<DataSyncValidationResultDto> ValidateAsync(
        DataSyncEntityType entityType,
        DataSyncTableDocument document,
        IReadOnlyList<DataSyncColumnMappingDto> mappings,
        DataSyncImportOptionsDto options,
        CancellationToken cancellationToken = default);

    Task<DataSyncDryRunPreviewDto> BuildDryRunPreviewAsync(
        DataSyncEntityType entityType,
        DataSyncTableDocument document,
        IReadOnlyList<DataSyncColumnMappingDto> mappings,
        DataSyncImportOptionsDto options,
        CancellationToken cancellationToken = default);
}
