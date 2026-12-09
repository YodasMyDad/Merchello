namespace Merchello.Core.Settings.Models;

/// <summary>
/// Determines whether tax rates are resolved from the shipping destination or warehouse/store origin address.
/// </summary>
public enum TaxCalculationSource
{
    /// <summary>
    /// Destination-based tax calculation using shipping/billing destination address (default).
    /// </summary>
    Destination = 0,

    /// <summary>
    /// Origin-based tax calculation using warehouse or store origin country/region.
    /// </summary>
    Origin = 10
}
