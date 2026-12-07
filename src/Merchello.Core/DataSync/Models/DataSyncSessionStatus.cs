namespace Merchello.Core.DataSync.Models;

public enum DataSyncSessionStatus
{
    Uploaded = 0,
    Mapped = 1,
    Validated = 2,
    Committed = 3,
    Expired = 4
}
