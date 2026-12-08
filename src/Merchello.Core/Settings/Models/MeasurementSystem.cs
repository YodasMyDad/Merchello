namespace Merchello.Core.Settings.Models;

/// <summary>
/// Display/input unit system for Backoffice product/package weight and dimensions.
/// Canonical DB persistence always remains metric (kg / cm).
/// </summary>
public enum MeasurementSystem
{
    /// <summary>
    /// Kilograms (kg) and centimeters (cm) — default.
    /// </summary>
    Metric = 0,

    /// <summary>
    /// Pounds (lb) and inches (in) in Backoffice UI, converted to/from metric for persistence.
    /// </summary>
    Imperial = 10
}
