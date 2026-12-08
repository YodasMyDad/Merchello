namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Summary of an Umbraco user group inspected during v1-to-v2 permission migration.
/// </summary>
public class UpgradeUserGroupDto
{
    public Guid Key { get; set; }
    public string Alias { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool HasContentAccess { get; set; }
    public bool HasMerchelloAccess { get; set; }
    public int MerchelloPermissionCount { get; set; }
    public bool IsAdminGroup { get; set; }
    public bool RecommendedForAccess { get; set; }
}
