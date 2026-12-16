namespace Merchello.Core.Products.Models;

/// <summary>
/// Mode used when adjusting variant prices in bulk.
/// </summary>
public enum BulkPriceAdjustmentMode
{
    SetFixed = 0,
    IncreaseAmount = 10,
    DecreaseAmount = 20,
    IncreasePercent = 30,
    DecreasePercent = 40
}
