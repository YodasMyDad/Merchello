namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Changes some store settings and leaves all others alone.
/// </summary>
public class ChangeStoreConfigurationDto
{
    /// <summary>
    /// The store the settings were loaded from. The request is refused when another store is active.
    /// </summary>
    public string? StoreKey { get; set; }

    public List<StoreSettingChangeDto> Changes { get; set; } = [];
}
