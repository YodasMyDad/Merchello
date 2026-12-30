namespace Merchello.Core.DataSync.Dtos;

public class DataSyncPricePreviewDto
{
    public string Sku { get; set; } = string.Empty;
    public decimal SourcePrice { get; set; }

    /// <summary>
    /// The price that is stored. It includes tax when <see cref="DataSyncDryRunPreviewDto.StorePricesIncludeTax"/> says so.
    /// </summary>
    public decimal StoredNetPrice { get; set; }

    /// <summary>
    /// The tax rate that is added or taken off, or 0 when the price is stored as it is.
    /// </summary>
    public decimal TaxRatePercent { get; set; }
}
