using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.DataSync.Models;

public class DataSyncRun
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;
    public Guid? StoreId { get; set; }
    public Guid? SessionId { get; set; }
    public DataSyncDirection Direction { get; set; }
    public DataSyncEntityType EntityType { get; set; }
    public string SourceAdapterAlias { get; set; } = "shopify-csv";
    public DataSyncRunStatus Status { get; set; } = DataSyncRunStatus.Queued;

    public string? RequestedByUserId { get; set; }
    public string? RequestedByUserName { get; set; }

    public string? InputFileName { get; set; }
    public string? InputFilePath { get; set; }
    public string? OutputFileName { get; set; }
    public string? OutputFilePath { get; set; }
    public string? ErrorReportFilePath { get; set; }
    public string? RedirectMapFilePath { get; set; }
    public string? OptionsJson { get; set; }
    public string? SummaryJson { get; set; }

    public DataSyncStage CurrentStage { get; set; } = DataSyncStage.Upload;
    public string? StageMessage { get; set; }
    public int TotalItems { get; set; }
    public int ItemsProcessed { get; set; }
    public int ItemsCreated { get; set; }
    public int ItemsUpdated { get; set; }
    public int ItemsSkipped { get; set; }
    public int ItemsFailed { get; set; }
    public int WarningCount { get; set; }
    public int ErrorCount { get; set; }
    public bool CancelRequested { get; set; }

    public DateTime? StartedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public DateTime? RevertedAtUtc { get; set; }
    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;
    public string? ErrorMessage { get; set; }

    public virtual ICollection<DataSyncIssue> Issues { get; set; } = [];
    public virtual ICollection<DataSyncRunRecord> Records { get; set; } = [];
}
