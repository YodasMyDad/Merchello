using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageManageProductTypeMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_manage_product_type";

    public string Description =>
        "Stages creation or rename of a ProductType for human review in Backoffice. When updating, fields you leave out stay as they are and null clears a value. The reviewer sees every changed field.";

    public string RequiredScope => McpScopes.CatalogStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","required":["name"],"properties":{"id":{"type":"string","description":"Optional existing product type GUID to rename."},"name":{"type":"string","description":"The alias of the product type follows its name."}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys => McpStageToolHelper.UntrustedOutputKeys;

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.ManageProductType, context, arguments, ct);
}
