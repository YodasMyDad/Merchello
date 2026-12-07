namespace Merchello.Core.DataSync.Dtos;

public class DataSyncPricePreviewDto
{
    public string Sku { get; set; } = string.Empty;
    public decimal SourcePrice { get; set; }
    public decimal StoredNetPrice { get; set; }
    public decimal TaxRatePercent { get; set; }
}
