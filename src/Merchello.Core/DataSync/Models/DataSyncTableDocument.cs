using Merchello.Core.DataSync.Dtos;

namespace Merchello.Core.DataSync.Models;

public class DataSyncTableDocument
{
    public List<string> Headers { get; init; } = [];
    public List<DataSyncTableRow> Rows { get; init; } = [];
    public DataSyncFileHealthDto FileHealth { get; init; } = new();
}
