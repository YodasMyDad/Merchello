namespace Merchello.Core.Products.Models;

/// <summary>
/// Mode used when adjusting variant compare-at (previous) prices in bulk.
/// </summary>
public enum BulkCompareAtPriceMode
{
    SetFixed = 0,
    IncreaseAmount = 10,
    DecreaseAmount = 20,
    IncreasePercent = 30,
    DecreasePercent = 40,
    SetFromCurrentPrice = 50,
    Clear = 60
}
