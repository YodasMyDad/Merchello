namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Result of importing v1 merchant settings from appsettings.json into MerchelloStore.
/// </summary>
public class ImportAppSettingsResultDto
{
    public bool ImportedToDatabase { get; set; }
    public int ImportedKeyCount { get; set; }
    public List<string> ImportedKeys { get; set; } = [];
    public List<string> RemovableAppSettingsKeys { get; set; } = [];
    public string Message { get; set; } = string.Empty;
}
