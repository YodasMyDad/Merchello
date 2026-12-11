namespace Merchello.AI.ContextResources;

/// <summary>
/// Resolved snapshot of a Merchello product collection for injection into an Umbraco.AI context.
/// </summary>
public sealed class MerchelloCollectionContextResourceData
{
    public Guid CollectionId { get; init; }
    public string CollectionName { get; init; } = string.Empty;
    public string CurrencyCode { get; init; } = string.Empty;
    public int TotalProducts { get; init; }
    public List<string> Products { get; init; } = [];
}
