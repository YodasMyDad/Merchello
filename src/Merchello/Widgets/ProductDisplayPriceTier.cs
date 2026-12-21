namespace Merchello.Widgets;

/// <summary>
/// Tax-adjusted, display-currency formatted quantity-break price tier for SSR Razor views and widgets.
/// </summary>
public sealed record ProductDisplayPriceTier(
    int MinQuantity,
    int? MaxQuantity,
    decimal UnitPrice,
    string FormattedUnitPrice,
    decimal? CompareAtPrice,
    string? FormattedCompareAtPrice,
    int? SavingsPercentage,
    string CurrencyCode,
    string CurrencySymbol,
    int DecimalPlaces,
    bool IncludesTax);
