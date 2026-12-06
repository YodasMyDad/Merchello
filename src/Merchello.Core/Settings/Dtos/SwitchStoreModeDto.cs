namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Request payload for switching the store between Simple and Advanced modes.
/// </summary>
public class SwitchStoreModeDto
{
    /// <summary>
    /// Target store mode ("simple" or "advanced").
    /// </summary>
    public string StoreMode { get; set; } = "simple";
}
