namespace Merchello.Core.Markets.Models;

/// <summary>
/// Psychological or nearest-unit rounding strategy applied when computing dynamic Market prices from FX conversion.
/// </summary>
public enum MarketRoundingRule
{
    None = 0,
    NearestWhole = 10,
    Dot99 = 20,
    Dot95 = 30
}
