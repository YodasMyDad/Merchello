namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Result of granting Merchello section access to Umbraco user groups.
/// </summary>
public class GrantUserGroupsAccessResultDto
{
    public int UpdatedCount { get; set; }
    public List<string> UpdatedGroupNames { get; set; } = [];
    public List<string> SkippedGroupNames { get; set; } = [];
}
