namespace Merchello.Core.ConfigSync.Dtos;

public class ConfigSyncMarketDto
{
    public Guid Id { get; set; }
    public string Alias { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public List<string> CountryCodes { get; set; } = [];
    public string CurrencyCode { get; set; } = "USD";
    public string? DefaultCulture { get; set; }
    public decimal PriceAdjustmentPercent { get; set; }
    public string RoundingRule { get; set; } = "None";
    public bool? PricesIncludeTax { get; set; }
    public bool IsDefault { get; set; }
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
}
