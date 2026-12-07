namespace Merchello.Core.DataSync.Models;

public enum DataSyncRunStatus
{
    Queued = 0,
    Running = 1,
    Completed = 2,
    CompletedWithErrors = 3,
    Failed = 4,
    Cancelled = 5,
    Reverted = 6
}
