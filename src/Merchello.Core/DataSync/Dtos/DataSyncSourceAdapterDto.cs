using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Dtos;

public class DataSyncSourceAdapterDto
{
    public string Alias { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<DataSyncEntityType> SupportedEntities { get; set; } = [];
    public bool SupportsApiPull { get; set; }
    public bool SupportsExport { get; set; }
}
