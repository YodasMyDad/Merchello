namespace Merchello.Core.Mcp.Proposals.Handlers;

/// <summary>
/// One variant of a new product, with the values it is saved with. The options of a product decide which variants it
/// gets, so the proposal lists each of them and the reviewer approves every value.
/// </summary>
internal sealed class McpNewProductVariant
{
    public string Name { get; set; } = string.Empty;
    public string? Sku { get; set; }
    public decimal Price { get; set; }
    public decimal CostOfGoods { get; set; }
    public bool AvailableForPurchase { get; set; }
    public bool CanPurchase { get; set; }
    public bool Default { get; set; }
    public List<McpNewProductStock>? Stock { get; set; }
}
