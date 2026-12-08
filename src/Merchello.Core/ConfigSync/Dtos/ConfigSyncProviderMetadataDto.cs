namespace Merchello.Core.ConfigSync.Dtos;

/// <summary>
/// Non-secret provider metadata exported in config snapshots (never includes API keys, secrets, or SettingsJson) (P6.1).
/// </summary>
public class ConfigSyncProviderMetadataDto
{
    public string ProviderType { get; set; } = string.Empty;
    public string ProviderKey { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool IsEnabled { get; set; }
    public bool IsTestMode { get; set; }
    public int SortOrder { get; set; }
}
