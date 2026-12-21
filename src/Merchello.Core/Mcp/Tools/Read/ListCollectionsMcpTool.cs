using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListCollectionsMcpTool(IProductCollectionService productCollectionService) : IMcpTool
{
    public string Name => "list_collections";
    public string Description => "Lists product collections with product counts.";
    public string RequiredScope => McpScopes.CatalogRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["name", "description", "slug"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var collections = await productCollectionService.GetProductCollectionsWithCounts(ct);
        return McpToolResult.Ok(new { collections });
    }
}
