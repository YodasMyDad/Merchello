using System.Text.Json;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListCustomOrderStatusesMcpTool(ICustomOrderStatusService customOrderStatusService) : IMcpTool
{
    public string Name => "list_custom_order_statuses";
    public string Description => "Lists merchant-defined custom order sub-statuses layered on top of Merchello's core OrderStatus workflow, including mapped statuses and email/webhook triggers.";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["name", "alias"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var statuses = await customOrderStatusService.GetAllAsync(ct);
        return McpToolResult.Ok(new
        {
            count = statuses.Count,
            statuses = statuses.Select(s => new
            {
                s.Id,
                s.Alias,
                s.Name,
                s.ColorHex,
                mappedOrderStatus = s.MappedOrderStatus.ToString(),
                s.SortOrder,
                s.IsActive,
                s.TriggerEmailTopic,
                s.TriggerWebhookTopic
            }).ToList()
        });
    }
}
