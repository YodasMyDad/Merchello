namespace Merchello.Core.Mcp.Proposals.Handlers;

/// <summary>
/// The stock record a variant of a new product gets at one warehouse.
/// </summary>
internal sealed class McpNewProductStock
{
    public Guid WarehouseId { get; set; }
    public int InitialStock { get; set; }
    public bool TrackStock { get; set; }
}
