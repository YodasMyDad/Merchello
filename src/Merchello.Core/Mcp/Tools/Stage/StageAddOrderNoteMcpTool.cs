using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageAddOrderNoteMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_add_order_note";

    public string Description =>
        "Stages adding an internal (or optional customer-visible) timeline note to an existing invoice/order for human review in Backoffice.";

    public string RequiredScope => McpScopes.OrdersStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","required":["invoiceId","text"],"properties":{"invoiceId":{"type":"string"},"text":{"type":"string","maxLength":2000},"visibleToCustomer":{"type":"boolean","default":false}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.AddOrderNote, context, arguments, ct);
}
