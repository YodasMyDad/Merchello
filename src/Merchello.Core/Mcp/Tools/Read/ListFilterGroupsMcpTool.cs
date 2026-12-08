using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListFilterGroupsMcpTool(IProductFilterService productFilterService) : IMcpTool
{
    public string Name => "list_filter_groups";
    public string Description => "Lists product filter groups and their filter values.";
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
        var groups = await productFilterService.GetFilterGroups(ct);
        return McpToolResult.Ok(new
        {
            filterGroups = groups.Select(g => new
            {
                g.Id,
                g.Name,
                g.SortOrder,
                filters = g.Filters.OrderBy(f => f.SortOrder).Select(f => new
                {
                    f.Id,
                    f.Name,
                    f.HexColour,
                    f.SortOrder
                }).ToList()
            }).ToList()
        });
    }
}
