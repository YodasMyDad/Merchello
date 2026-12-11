using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Dtos;

public class DataSyncRunDto
{
    public Guid Id { get; set; }
    public Guid? StoreId { get; set; }
    public Guid? SessionId { get; set; }
    public DataSyncDirection Direction { get; set; }
    public string DirectionLabel { get; set; } = string.Empty;
    public DataSyncEntityType EntityType { get; set; }
    public string EntityTypeLabel { get; set; } = string.Empty;
    public string SourceAdapterAlias { get; set; } = string.Empty;
    public DataSyncRunStatus Status { get; set; }
    public string StatusLabel { get; set; } = string.Empty;
    public string StatusCssClass { get; set; } = string.Empty;
    public DataSyncStage CurrentStage { get; set; }
    public string? StageMessage { get; set; }
    public int TotalItems { get; set; }
    public int ItemsProcessed { get; set; }
    public int ItemsCreated { get; set; }
    public int ItemsUpdated { get; set; }
    public int ItemsSkipped { get; set; }
    public int ItemsFailed { get; set; }
    public int WarningCount { get; set; }
    public int ErrorCount { get; set; }
    public int ProgressPercent { get; set; }
    public string? RequestedByUserName { get; set; }
    public string? InputFileName { get; set; }
    public string? OutputFileName { get; set; }
    public bool CanCancel { get; set; }
    public bool CanRevert { get; set; }
    public bool HasExportArtifact { get; set; }
    public bool HasErrorReport { get; set; }
    public bool HasRedirectMap { get; set; }
    public DateTime? StartedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public DateTime? RevertedAtUtc { get; set; }
    public DateTime DateCreatedUtc { get; set; }
    public string? ErrorMessage { get; set; }
    public DataSyncRunSummaryDto? Summary { get; set; }
}
