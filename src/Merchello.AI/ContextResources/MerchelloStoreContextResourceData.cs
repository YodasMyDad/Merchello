namespace Merchello.AI.ContextResources;

/// <summary>
/// Resolved snapshot of a Merchello store for injection into an Umbraco.AI context.
/// </summary>
public sealed class MerchelloStoreContextResourceData
{
    public string StoreName { get; init; } = string.Empty;
    public string StoreKey { get; init; } = "default";
    public string CurrencyCode { get; init; } = string.Empty;
    public string DefaultShippingCountry { get; init; } = string.Empty;
    public bool DisplayPricesIncTax { get; init; }
    public string? WebsiteUrl { get; init; }
    public int LowStockThreshold { get; init; }
    public List<string> Warehouses { get; init; } = [];
    public List<string> Markets { get; init; } = [];
}
