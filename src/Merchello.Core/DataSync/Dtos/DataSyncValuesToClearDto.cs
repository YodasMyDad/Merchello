namespace Merchello.Core.DataSync.Dtos;

/// <summary>
/// The number of existing values that the blank cells of one column clear.
/// </summary>
public class DataSyncValuesToClearDto
{
    public string Column { get; set; } = string.Empty;
    public int Count { get; set; }
}
