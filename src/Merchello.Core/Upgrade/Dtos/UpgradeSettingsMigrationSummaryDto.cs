namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Summary of v1 merchant settings found in appsettings.json versus persisted Backoffice Store Settings.
/// </summary>
public class UpgradeSettingsMigrationSummaryDto
{
    public bool HasPersistedStoreRow { get; set; }
    public List<string> LingeringAppSettingsKeys { get; set; } = [];
    public Dictionary<string, string> PreviewValues { get; set; } = [];
}
