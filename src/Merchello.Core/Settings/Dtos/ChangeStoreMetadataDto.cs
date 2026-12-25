namespace Merchello.Core.Settings.Dtos;

/// <summary>
/// Changes single store details. Everything that is not named stays as it is.
/// </summary>
public class ChangeStoreMetadataDto
{
    /// <summary>
    /// Fields: <c>displayName</c>, <c>isActive</c>, <c>isDefault</c>, <c>sortOrder</c> and <c>storeMode</c>.
    /// </summary>
    public List<StoreSettingChangeDto> Changes { get; set; } = [];

    public List<Guid> AddAllowedUserGroupKeys { get; set; } = [];

    public List<Guid> RemoveAllowedUserGroupKeys { get; set; } = [];
}
