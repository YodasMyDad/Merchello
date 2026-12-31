namespace Merchello.Core.Settings.Services.Parameters;

public class ChangeProductStoresParameters
{
    public required Guid ProductRootId { get; init; }

    public IReadOnlyCollection<Guid> AddStoreIds { get; init; } = [];

    public IReadOnlyCollection<Guid> RemoveStoreIds { get; init; } = [];
}
