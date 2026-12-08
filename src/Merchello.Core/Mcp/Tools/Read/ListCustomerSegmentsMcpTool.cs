using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListCustomerSegmentsMcpTool(ICustomerSegmentService segmentService) : IMcpTool
{
    public string Name => "list_customer_segments";
    public string Description => "Lists customer segments (manual and automated) without exposing raw customer PII lists.";
    public string RequiredScope => McpScopes.CustomersRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Customers.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["name", "description"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var segments = await segmentService.GetAllAsync(ct);
        return McpToolResult.Ok(new
        {
            segments = segments.Select(s => new
            {
                s.Id,
                s.Name,
                s.Description,
                segmentType = s.SegmentType.ToString(),
                s.IsActive,
                s.IsSystemSegment,
                s.DateCreated
            }).ToList()
        });
    }
}
