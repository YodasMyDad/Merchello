namespace Merchello.Core.DataSync.Models;

public enum DataSyncUpdateMode
{
    CreateAndUpdate = 0,
    CreateOnly = 1,
    PatchNonEmpty = 2
}
