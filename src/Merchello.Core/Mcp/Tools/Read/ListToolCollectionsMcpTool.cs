using System.Text.Json;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Microsoft.Extensions.DependencyInjection;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListToolCollectionsMcpTool(IServiceProvider serviceProvider) : IMcpTool
{
    public string Name => "list_tool_collections";
    public string Description => "Lists available Merchello MCP workflow modes, tool collections, interaction slices, active request filters, and authorized tool counts per collection.";
    public string RequiredScope => McpScopes.McpRead;
    public IReadOnlyList<string> RequiredPermissions => [];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var registry = serviceProvider.GetService<IMcpToolRegistry>();
        var authorizedTools = registry != null ? registry.GetAuthorizedTools(context.Auth) : [];

        var collections = authorizedTools
            .GroupBy(t => t.Collection, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new
            {
                collection = g.Key,
                toolCount = g.Count(),
                readCount = g.Count(t => t.ReadOnlyHint),
                stageCount = g.Count(t => t.IsStageTool),
                slices = g.Select(t => t.Slice).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s).ToList(),
                tools = g.Select(t => t.Name).OrderBy(n => n).ToList()
            })
            .ToList();

        var activeFilter = context.Auth.ToolFilter;
        return Task.FromResult(McpToolResult.Ok(new
        {
            totalAuthorizedTools = authorizedTools.Count,
            allowWriteProposals = context.Auth.AllowWriteProposals,
            activeFilter = activeFilter == null
                ? null
                : new
                {
                    readOnly = activeFilter.EffectiveReadOnly,
                    modes = activeFilter.Modes.OrderBy(x => x).ToList(),
                    includeCollections = activeFilter.IncludeCollections.OrderBy(x => x).ToList(),
                    excludeCollections = activeFilter.ExcludeCollections.OrderBy(x => x).ToList(),
                    includeSlices = activeFilter.IncludeSlices.OrderBy(x => x).ToList(),
                    excludeSlices = activeFilter.ExcludeSlices.OrderBy(x => x).ToList()
                },
            filterHint = "Reduce context window usage by appending ?modes=catalog, ?collections=orders,customers, ?slices=read,list,search, or ?readonly=true (or X-Merchello-Mcp-* headers) to /merchello/mcp.",
            modes = McpToolCatalogMetadata.AllModes.Select(m => new
            {
                m.Name,
                m.Description,
                m.Collections,
                m.ReadOnly
            }).ToList(),
            slices = McpToolCatalogMetadata.AllSlices,
            collections
        }));
    }
}
