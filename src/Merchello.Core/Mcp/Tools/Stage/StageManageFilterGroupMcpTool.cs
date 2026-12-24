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
        "Stages creation or update of a ProductFilterGroup and its ProductFilter values for human review in Backoffice. When updating, fields you leave out stay as they are and null clears a value. The reviewer sees every changed field.";

    public string RequiredScope => McpScopes.CatalogStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","properties":{"id":{"type":"string","description":"Optional existing filter group GUID to update."},"name":{"type":"string"},"sortOrder":{"type":"integer"},"filters":{"type":"array","items":{"type":"object","properties":{"id":{"type":"string"},"name":{"type":"string","description":"Required for a new filter."},"hexColour":{"type":["string","null"]},"sortOrder":{"type":"integer"}}},"description":"Filters to add (without id) or change (with id). Filters you do not list stay as they are."}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys => McpStageToolHelper.UntrustedOutputKeys;

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.ManageFilterGroup, context, arguments, ct);
}
