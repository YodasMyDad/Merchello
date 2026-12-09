using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageManagePriceListMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_manage_price_list";
    public string Description => "Stages creating or updating a fixed multi-currency/member-tier Price List and/or upserting up to 100 variant price entries for human approval in Backoffice.";
    public string RequiredScope => McpScopes.CatalogStage;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];
    public bool IsStageTool => true;
    public string InputSchemaJson => """{"type":"object","properties":{"id":{"type":"string","format":"uuid","description":"Omit to create a new price list, or provide UUID to update."},"name":{"type":"string"},"alias":{"type":"string"},"currencyCode":{"type":"string","minLength":3,"maxLength":3},"pricesIncludeTax":{"type":"boolean"},"priority":{"type":"integer","default":1000},"isActive":{"type":"boolean","default":true},"startsAtUtc":{"type":"string","format":"date-time"},"endsAtUtc":{"type":"string","format":"date-time"},"assignments":{"type":"array","items":{"type":"object","properties":{"assignmentType":{"type":"string","enum":["Market","CustomerSegment","MemberGroup"]},"marketId":{"type":"string","format":"uuid"},"customerSegmentId":{"type":"string","format":"uuid"},"memberGroupKey":{"type":"string","format":"uuid"},"memberGroupName":{"type":"string"}}}},"entries":{"type":"array","maxItems":100,"items":{"type":"object","required":["productId","price"],"properties":{"productId":{"type":"string","format":"uuid"},"currencyCode":{"type":"string"},"price":{"type":"number","minimum":0},"compareAtPrice":{"type":"number","minimum":0},"minQuantity":{"type":"integer","minimum":1,"default":1},"pricesIncludeTax":{"type":"boolean"}}}}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["title", "summary", "oldValue", "newValue"], StringComparer.OrdinalIgnoreCase);

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.ManagePriceList, context, arguments, ct);
}
