using Merchello.Core.Markets.Models;

namespace Merchello.Core.Markets.Dtos;

public class MarketDto
{
    public Guid Id { get; set; }
    public Guid? StoreId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Alias { get; set; } = string.Empty;
    public string CurrencyCode { get; set; } = "USD";
    public string? DefaultCulture { get; set; }
    public bool? PricesIncludeTax { get; set; }
    public bool? ShippingPricesIncludeTax { get; set; }
    public decimal PercentageAdjustment { get; set; }
    public MarketRoundingRule RoundingRule { get; set; }
    public bool IsDefault { get; set; }
    public bool IsActive { get; set; }
    public int SortOrder { get; set; }
    public List<string> CountryCodes { get; set; } = [];
    public DateTime DateCreatedUtc { get; set; }
    public DateTime DateUpdatedUtc { get; set; }
}
