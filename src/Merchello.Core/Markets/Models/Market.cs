using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Markets.Models;

/// <summary>
/// Regional sales market defining country coverage, currency, optional gross-tax override,
/// percentage price adjustment, and psychological FX rounding rules (P4.2).
/// </summary>
public class Market
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid? StoreId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Alias { get; set; } = string.Empty;

    public string CurrencyCode { get; set; } = "USD";

    public string? DefaultCulture { get; set; }

    /// <summary>
    /// Optional per-market override for catalog gross (tax-inclusive) pricing. Null inherits Store setting.
    /// </summary>
    public bool? PricesIncludeTax { get; set; }

    /// <summary>
    /// Optional per-market override for shipping gross (tax-inclusive) pricing. Null inherits Store setting.
    /// </summary>
    public bool? ShippingPricesIncludeTax { get; set; }

    /// <summary>
    /// Optional percentage markup/markdown applied before FX rounding (e.g., 10 = +10%, -5 = -5%).
    /// </summary>
    public decimal PercentageAdjustment { get; set; }

    public MarketRoundingRule RoundingRule { get; set; } = MarketRoundingRule.None;

    public bool IsDefault { get; set; }

    public bool IsActive { get; set; } = true;

    public int SortOrder { get; set; }

    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;

    public DateTime DateUpdatedUtc { get; set; } = DateTime.UtcNow;

    public ICollection<MarketCountry> Countries { get; set; } = [];
}
