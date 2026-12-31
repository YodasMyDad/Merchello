using Merchello.Core.Settings.Dtos;

namespace Merchello.Core.Settings.Services.Parameters;

public class ChangeStoreMetadataParameters
{
    public required Guid StoreId { get; init; }

    public IReadOnlyList<StoreSettingChangeDto> Changes { get; init; } = [];

    public IReadOnlyCollection<Guid> AddAllowedUserGroupKeys { get; init; } = [];

    public IReadOnlyCollection<Guid> RemoveAllowedUserGroupKeys { get; init; } = [];

    /// <summary>
    /// Whether the caller may archive or reactivate the store, make it the default and choose its user groups.
    /// </summary>
    public bool CanChangeAdministratorFields { get; init; }
}
