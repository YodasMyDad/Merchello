namespace Merchello.Core.ConfigSync.Dtos;

public class ConfigSyncMarketDto : ConfigSyncSectionDto
{
    public Guid Id { get; set; }
    public string Alias { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// All countries of the market. Countries that are not in the list are removed on import, and an empty list removes
    /// them all. <c>null</c>, or a file without the list, leaves the countries alone.
    /// </summary>
    public List<string>? CountryCodes { get; set; } = [];

    public string CurrencyCode { get; set; } = "USD";
    public string? DefaultCulture { get; set; }
    public decimal PriceAdjustmentPercent { get; set; }
    public string RoundingRule { get; set; } = "None";
    public bool? PricesIncludeTax { get; set; }

    /// <summary>
    /// Whether shipping prices include tax: <c>Inherit</c> (as the store), <c>Included</c> or <c>Excluded</c>. A file
    /// without it leaves the target alone. It is text because <c>null</c> cannot mean both "inherit" and "not in the file".
    /// </summary>
    public string? ShippingTaxMode { get; set; }

    public bool IsDefault { get; set; }
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
}
