using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageReleaseSupplierFulfilmentMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_release_supplier_fulfilment";

    public string Description =>
        "Stages explicit Supplier Direct fulfilment release for a paid, unsubmitted order. Requires Merchello.Orders.Write + Merchello.Orders.Fulfil permissions and RELEASE FULFILMENT typed confirmation in Backoffice.";

    public string RequiredScope => McpScopes.OrdersStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Orders.Write, MerchelloPermissions.Orders.Fulfil];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","required":["orderId"],"properties":{"orderId":{"type":"string","description":"Order GUID to release for Supplier Direct fulfilment."}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.ReleaseSupplierFulfilment, context, arguments, ct);
}
