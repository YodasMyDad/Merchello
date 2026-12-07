namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Request to persist detected v1 appsettings.json merchant values into MerchelloStore.
/// </summary>
public class ImportAppSettingsDto
{
    /// <summary>
    /// When false and a MerchelloStore row already exists, existing Backoffice values are preserved
    /// and only removable appsettings.json keys are reported.
    /// </summary>
    public bool OverwriteExisting { get; set; }
}
