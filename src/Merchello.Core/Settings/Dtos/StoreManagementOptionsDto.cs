namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Picker options returned to Backoffice Store management UI so developers do not have to paste raw GUIDs.
/// </summary>
public class StoreManagementOptionsDto
{
    public List<StoreUserGroupOptionDto> UserGroups { get; set; } = [];
    public List<StoreUmbracoRootOptionDto> UmbracoRoots { get; set; } = [];
}
