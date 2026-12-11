namespace Merchello.AI.ContextResources;

/// <summary>
/// Resolved snapshot of a Merchello product root for injection into an Umbraco.AI context.
/// </summary>
public sealed class MerchelloProductContextResourceData
{
    public Guid ProductRootId { get; init; }
    public string RootName { get; init; } = string.Empty;
    public string CurrencyCode { get; init; } = string.Empty;
    public string? ProductTypeName { get; init; }
    public string? TaxGroupName { get; init; }
    public bool IsDigitalProduct { get; init; }
    public string? Description { get; init; }
    public string? PageTitle { get; init; }
    public string? MetaDescription { get; init; }
    public List<string> Options { get; init; } = [];
    public List<string> Variants { get; init; } = [];
}
