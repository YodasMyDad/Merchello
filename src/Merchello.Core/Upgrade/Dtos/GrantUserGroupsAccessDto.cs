namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Request to grant Merchello section access and a granular permission preset to selected user groups.
/// </summary>
public class GrantUserGroupsAccessDto
{
    public List<Guid> UserGroupKeys { get; set; } = [];

    /// <summary>
    /// "full" | "store-manager" | "catalog-editor" | "order-fulfilment" | "read-only"
    /// </summary>
    public string PermissionPreset { get; set; } = "full";
}
