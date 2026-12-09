namespace Merchello.Core.Settings.Models;

/// <summary>
/// Controls how line and order tax calculations are rounded.
/// Default (0) preserves existing Merchello 2.x calculation behavior.
/// </summary>
public enum OrderRoundingMode
{
    /// <summary>
    /// Preserves existing Merchello 2.x per-line tax rounding behavior.
    /// </summary>
    Default = 0,

    /// <summary>
    /// Rounds tax per individual unit before multiplying by quantity.
    /// </summary>
    Unit = 10,

    /// <summary>
    /// Rounds tax at each line item total before summing.
    /// </summary>
    Line = 20,

    /// <summary>
    /// Accumulates unrounded line tax and rounds once at the order total level.
    /// </summary>
    Total = 30
}
