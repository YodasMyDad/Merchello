using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageIssueGiftCardMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_issue_gift_card";
    public string Description => "Stages issuing a new store gift card for human review and typed confirmation ('ISSUE GIFT CARD') in Backoffice. Never accepts or exposes raw gift card codes/PINs via MCP.";
    public string RequiredScope => McpScopes.OrdersStage;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Write];
    public bool IsStageTool => true;
    public string InputSchemaJson => """{"type":"object","required":["initialBalance"],"properties":{"initialBalance":{"type":"number","minimum":0.01,"maximum":10000},"currencyCode":{"type":"string","description":"Optional 3-letter ISO currency code; defaults to store currency."},"cardType":{"type":"string","enum":["Digital","Physical"],"default":"Digital"},"isReloadable":{"type":"boolean","default":false},"activateImmediately":{"type":"boolean","default":true},"generatePin":{"type":"boolean","default":false},"issuedToCustomerId":{"type":"string","format":"uuid"},"recipientEmail":{"type":"string"},"recipientName":{"type":"string"},"personalMessage":{"type":"string"},"expirationDate":{"type":"string","format":"date-time"},"batchNumber":{"type":"string"}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["title", "summary", "oldValue", "newValue"], StringComparer.OrdinalIgnoreCase);

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.IssueGiftCard, context, arguments, ct);
}
