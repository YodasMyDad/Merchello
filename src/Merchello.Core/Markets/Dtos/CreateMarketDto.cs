using System.ComponentModel.DataAnnotations;
using Merchello.Core.Markets.Models;

namespace Merchello.Core.Markets.Dtos;

public class CreateMarketDto
{
    [Required]
    [MaxLength(200)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(100)]
    public string? Alias { get; set; }

    [Required]
    [MaxLength(3)]
    public string CurrencyCode { get; set; } = "USD";

    [MaxLength(20)]
    public string? DefaultCulture { get; set; }

    public bool? PricesIncludeTax { get; set; }

    public bool? ShippingPricesIncludeTax { get; set; }

    public decimal PercentageAdjustment { get; set; }

    public MarketRoundingRule RoundingRule { get; set; } = MarketRoundingRule.None;

    public bool IsDefault { get; set; }

    public bool IsActive { get; set; } = true;

    public int SortOrder { get; set; }

    public List<string> CountryCodes { get; set; } = [];
}
