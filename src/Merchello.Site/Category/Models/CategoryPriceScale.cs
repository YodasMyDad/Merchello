namespace Merchello.Site.Category.Models;

/// <summary>
/// The scale of the price slider: its ends, and the tax rate that turns a value on it into the price a card shows.
/// </summary>
/// <param name="Min">The lowest price on a card</param>
/// <param name="Max">The highest price on a card</param>
/// <param name="TaxRate">
/// The one tax rate of the collection. 0 when the scale needs no tax on top: prices are shown without tax, or the
/// collection mixes rates and tax is already inside the values on the scale.
/// </param>
/// <param name="HomeTaxRate">
/// The home tax rate that cross-border dynamic VAT replaces with <paramref name="TaxRate"/>, or null when it does not.
/// </param>
public record CategoryPriceScale(decimal Min, decimal Max, decimal TaxRate, decimal? HomeTaxRate = null);
