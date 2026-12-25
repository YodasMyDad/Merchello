using System.Text.Json;

namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// A setting that was not saved because somebody else changed it after the caller loaded it.
/// </summary>
public class StoreSettingConflictDto
{
    public string Field { get; set; } = string.Empty;

    public JsonElement ExpectedValue { get; set; }

    /// <summary>
    /// The value now. Send it as the expected value to confirm the change.
    /// </summary>
    public JsonElement CurrentValue { get; set; }
}
