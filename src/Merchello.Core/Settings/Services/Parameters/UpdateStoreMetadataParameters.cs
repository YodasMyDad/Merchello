using Merchello.Core.Settings.Models;

namespace Merchello.Core.Settings.Services.Parameters;

public class UpdateStoreMetadataParameters
{
    public required Guid StoreId { get; init; }
    public required string DisplayName { get; init; }
    public bool IsActive { get; init; } = true;
    public bool IsDefault { get; init; }
    public int SortOrder { get; init; }
    public StoreMode? StoreMode { get; init; }
    public List<Guid>? AllowedUserGroupKeys { get; init; }
}
