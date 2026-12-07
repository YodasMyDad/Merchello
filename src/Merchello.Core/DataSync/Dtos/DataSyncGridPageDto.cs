namespace Merchello.Core.DataSync.Dtos;

public class DataSyncGridPageDto
{
    public List<string> Columns { get; set; } = [];
    public List<DataSyncGridRowDto> Items { get; set; } = [];
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalItems { get; set; }
    public int TotalPages { get; set; }
    public bool HasPreviousPage { get; set; }
    public bool HasNextPage { get; set; }
}
