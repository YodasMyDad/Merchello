namespace Merchello.Core.Settings.Services.Parameters;

public class ChangeStoreProductsParameters
{
    public required Guid StoreId { get; init; }

    /// <summary>
    /// Null keeps the current setting.
    /// </summary>
    public bool? RestrictCatalogToAssignedProducts { get; init; }

    public IReadOnlyCollection<Guid> AddProductRootIds { get; init; } = [];

    public IReadOnlyCollection<Guid> RemoveProductRootIds { get; init; } = [];
}
