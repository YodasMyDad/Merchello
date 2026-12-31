namespace Merchello.Core.DataSync.Models;

/// <summary>
/// The kinds of existing records that an import can remove because the file does not list them.
/// </summary>
public enum DataSyncRemovalKind
{
    Variant = 0,
    Picture = 1,
    Rate = 2,
    ExcludedRegion = 3
}
