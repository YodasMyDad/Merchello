namespace Merchello.Core.Products.Services.Parameters;

public class CloneProductParameters
{
    public required Guid SourceProductRootId { get; init; }
    public string? NewRootName { get; init; }
    public string? SkuSuffix { get; init; }
    public bool ZeroStock { get; init; } = true;
    public bool CopyMedia { get; init; } = true;
    public bool CopyCollections { get; init; } = true;
    public bool CopyTags { get; init; } = true;
    public bool CopyFilters { get; init; } = true;
    public bool CopyPackages { get; init; } = true;
    public string? ActorName { get; init; }
}
