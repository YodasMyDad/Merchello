using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.ProductFeeds.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListProductFeedsMcpTool(IProductFeedService productFeedService) : IMcpTool
{
    public string Name => "list_product_feeds";
    public string Description => "Lists configured product feeds (Google Shopping, OpenAI Commerce, etc.) and their status.";
    public string RequiredScope => McpScopes.CatalogRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["name", "slug", "lastError"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var feeds = await productFeedService.GetFeedsAsync(ct);
        return McpToolResult.Ok(new { feeds });
    }
}
