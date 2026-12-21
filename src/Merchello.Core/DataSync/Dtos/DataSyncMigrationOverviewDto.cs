namespace Merchello.Core.DataSync.Dtos;

public class DataSyncMigrationOverviewDto
{
    public int ProductRootCount { get; set; }
    public int VariantCount { get; set; }
    public int WarehouseCount { get; set; }
    public int ShippingOptionCount { get; set; }
    public int CustomerCount { get; set; }
    public int CustomerAddressCount { get; set; }
    public int PendingActivationCustomerCount { get; set; }
    public int TotalInvoiceCount { get; set; }
    public int ImportedInvoiceCount { get; set; }
    public int ReviewCount { get; set; }
    public string StoreCurrencyCode { get; set; } = "USD";
    public string InvoiceNumberPrefix { get; set; } = "INV-";
    public bool IsSimpleMode { get; set; }
    public Guid? DefaultWarehouseId { get; set; }
    public DataSyncRunDto? ActiveRun { get; set; }
    public List<DataSyncRunDto> RecentRuns { get; set; } = [];
    public List<DataSyncSourceAdapterDto> Adapters { get; set; } = [];
}
