using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Dtos;

/// <summary>
/// The number of existing records of one kind that the file does not list and that a full import removes.
/// </summary>
public class DataSyncRecordsToRemoveDto
{
    public DataSyncRemovalKind Kind { get; set; }
    public int Count { get; set; }
}
