using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageBulkCatalogUpdateMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_bulk_catalog_update";

    public string Description =>
        "Stages a bulk catalog update across 1 to 100 explicit variant productIds[] (no wildcards) for price adjustments, tax group assignment, collection add/remove, availability toggle, or stock updates. Requires typed confirmation 'UPDATE N VARIANTS' in Backoffice.";

    public string RequiredScope => McpScopes.CatalogStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","required":["productIds"],"properties":{"productIds":{"type":"array","minItems":1,"maxItems":100,"items":{"type":"string"},"description":"Explicit variant GUIDs (1-100 max; wildcards forbidden)."},"priceAdjustment":{"type":"object","required":["mode","value"],"properties":{"mode":{"type":"string","enum":["percent","fixed","set"]},"value":{"type":"number"}}},"taxGroupId":{"type":"string"},"availableForPurchase":{"type":"boolean"},"addCollectionIds":{"type":"array","items":{"type":"string"}},"removeCollectionIds":{"type":"array","items":{"type":"string"}},"stockAdjustment":{"type":"object","required":["warehouseId","mode","quantity"],"properties":{"warehouseId":{"type":"string"},"mode":{"type":"string","enum":["set","delta"]},"quantity":{"type":"integer"}}}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.BulkCatalogUpdate, context, arguments, ct);
}
