using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Dtos;

public class StartDataSyncExportDto
{
    public DataSyncEntityType EntityType { get; set; } = DataSyncEntityType.Products;
    public string SourceAdapterAlias { get; set; } = "shopify-csv";
    public DateTime? FromDateUtc { get; set; }
    public DateTime? ToDateUtc { get; set; }
}
