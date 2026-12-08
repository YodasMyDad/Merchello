using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListProductTypesMcpTool(IProductTypeService productTypeService) : IMcpTool
{
    public string Name => "list_product_types";
    public string Description => "Lists all product types configured in the store.";
    public string RequiredScope => McpScopes.CatalogRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["name"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var types = await productTypeService.GetProductTypes(ct);
        return McpToolResult.Ok(new
        {
            productTypes = types.Select(t => new { t.Id, t.Name, t.Alias }).ToList()
        });
    }
}
