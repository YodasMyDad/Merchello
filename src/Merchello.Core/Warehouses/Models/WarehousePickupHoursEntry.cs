namespace Merchello.Core.Warehouses.Models;

/// <summary>
/// Represents a single day's Click &amp; Collect pickup operating hours for a warehouse/store location.
/// </summary>
public class WarehousePickupHoursEntry
{
    /// <summary>
    /// Day of the week (Sunday = 0 through Saturday = 6).
    /// </summary>
    public DayOfWeek DayOfWeek { get; set; }

    /// <summary>
    /// Whether local pickup collection is open on this day.
    /// </summary>
    public bool IsOpen { get; set; }

    /// <summary>
    /// Opening time in 24-hour HH:mm format (e.g., "09:00").
    /// </summary>
    public string? OpenTime { get; set; }

    /// <summary>
    /// Closing time in 24-hour HH:mm format (e.g., "17:30").
    /// </summary>
    public string? CloseTime { get; set; }
}
