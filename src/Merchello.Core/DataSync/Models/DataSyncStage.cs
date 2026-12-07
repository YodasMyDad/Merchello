namespace Merchello.Core.DataSync.Models;

public enum DataSyncStage
{
    Upload = 0,
    FileHealth = 1,
    Mapping = 2,
    Validation = 3,
    DryRun = 4,
    Images = 5,
    Import = 6,
    Export = 7,
    Verification = 8,
    Revert = 9,
    System = 10
}
