namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Response containing Umbraco user groups eligible for Merchello section access migration.
/// </summary>
public class UpgradeUserGroupsResponseDto
{
    public bool CanManageUserGroups { get; set; }
    public List<UpgradeUserGroupDto> Groups { get; set; } = [];
}
