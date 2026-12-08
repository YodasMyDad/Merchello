using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageManageFilterGroupMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_manage_filter_group";

    public string Description =>
        "Stages creation or update of a ProductFilterGroup and its ProductFilter values for human review in Backoffice.";

    public string RequiredScope => McpScopes.CatalogStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","properties":{"id":{"type":"string","description":"Optional existing filter group GUID to update."},"name":{"type":"string"},"sortOrder":{"type":"integer"},"filters":{"type":"array","items":{"type":"object","required":["name"],"properties":{"id":{"type":"string"},"name":{"type":"string"},"hexColour":{"type":"string"},"sortOrder":{"type":"integer"}}}}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.ManageFilterGroup, context, arguments, ct);
}
